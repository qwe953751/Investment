#!/usr/bin/env python3
"""原生備份：全部 SQL 的 CMS AES-256-GCM 密文 + 最後寫入的完整性清單。

所有 SQL／解密內容只在 0700 暫存目錄；不印出連線資訊、SQL 資料列或原始錯誤。
validate 不需要正式庫權限。prepare-test 只產出拋棄式資料庫的測試資料。
cycle 只讀快照目錄，回答「本收盤週期內是不是已經有一份通過驗證的備份」，不連資料庫。
"""
import argparse
from contextlib import ExitStack
from datetime import date, datetime, timedelta, timezone
import gzip
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
from urllib.parse import parse_qsl, unquote, urlsplit
from zoneinfo import ZoneInfo

ROOT = Path(__file__).resolve().parent.parent
TAIPEI = ZoneInfo('Asia/Taipei')
# 收盤週期從台北 18:00 起算：當天收盤行情與盤後同步完成的時刻，也是每日快照判斷「今天完成了沒」的分界。
# 必須等於 CollectionSchedule.DailyRefresh（C#）與 scripts/daily-snapshot-done.mjs 的 DAILY_REFRESH_HOUR；
# tests/Invest.Web.Tests/DailySnapshotWorkflowTests.cs 的契約測試會盯著。
CYCLE_HOUR = 18
LEGACY_PROTECTED = (
    'access_share_links', 'asset_operation_group_columns', 'asset_operation_snapshots',
    'asset_operation_sync_operations', 'asset_operation_sync_state', 'ocr_evaluations',
    'ocr_jobs', 'ocr_user_routing', 'ocr_workers',
)
PERFORMANCE_VALUATIONS = 'asset_performance_valuations'
STOCK_REVIEW = 'asset_stock_review'
VALUATION_PROTECTED = (*LEGACY_PROTECTED, PERFORMANCE_VALUATIONS)
REVIEW_PROTECTED = (*VALUATION_PROTECTED, STOCK_REVIEW)
ASSET_SNAPSHOTS = ('asset_value_snapshots', 'asset_account_value_snapshots', 'asset_snapshot_jobs')
ASSET_ACCOUNT_ARCHIVE = 'asset_account_archive'
SNAPSHOT_PROTECTED = (*REVIEW_PROTECTED, *ASSET_SNAPSHOTS)
PROTECTED = (*SNAPSHOT_PROTECTED, ASSET_ACCOUNT_ARCHIVE)
# material_events 不在 pg_dump 裡，但有自己的每日檔案（見 export_material_events），不是不備份。
MATERIAL_EVENTS = 'material_events'
OMITTED = ('daily_quotes', 'intraday_quotes', 'intraday_runs', 'intraday_topic_heat',
           'monthly_revenue', 'revenue_history', 'revenue_latest', MATERIAL_EVENTS, 'device_sessions')
PRIVATE = ('private_notes', 'admin_bgm')
MATERIAL_DIR = 'material-events'
MATERIAL_COLUMNS = ('ticker', 'announced_on', 'announced_time', 'subject', 'clause', 'occurred_on',
                    'detail', 'updated_at')
# 往回多抓一天：寫入中的交易 updated_at 早於快照、提交卻晚於快照時，下一份還抓得到。重複的列還原時會合併。
MATERIAL_OVERLAP = timedelta(days=1)


def run(args, *, env=None, data=None):
    result = subprocess.run([str(a) for a in args], input=data, capture_output=True, env=env)
    if result.returncode:
        # PostgreSQL 的原始錯誤可能包含資料列或 URI，不能送進 Actions log。
        raise RuntimeError(f'{Path(args[0]).name} failed (exit {result.returncode}); credentials/data suppressed')
    return result.stdout


def tool(name):
    explicit = os.environ.get({'pg_dump': 'PG_DUMP', 'psql': 'PSQL', 'openssl': 'OPENSSL'}[name])
    candidates = [explicit, shutil.which(name)]
    if name in ('pg_dump', 'psql'):
        candidates.insert(1, '/opt/homebrew/opt/libpq/bin/' + name)
    else:
        candidates.insert(1, '/opt/homebrew/opt/openssl@3/bin/openssl')
    for candidate in candidates:
        if candidate and Path(candidate).is_file():
            return candidate
    raise RuntimeError(f'missing executable: {name}')


def db_env(variable):
    value = os.environ.get(variable)
    if not value:
        raise RuntimeError(f'{variable} is required')
    uri = urlsplit(value)
    if uri.scheme not in ('postgres', 'postgresql') or not uri.hostname or not uri.username:
        raise RuntimeError(f'{variable} must be a PostgreSQL connection URI')
    # PGDATABASE 環境變數不會像 -d 一樣展開 URI；逐項傳遞也避免密碼出現在程序參數。
    env = dict(os.environ, PGHOST=uri.hostname, PGPORT=str(uri.port or 5432),
               PGUSER=unquote(uri.username), PGPASSWORD=unquote(uri.password or ''),
               PGDATABASE=unquote(uri.path.lstrip('/')), PGCONNECT_TIMEOUT='20')
    options = {'sslmode': 'PGSSLMODE', 'sslrootcert': 'PGSSLROOTCERT', 'options': 'PGOPTIONS',
               'application_name': 'PGAPPNAME', 'connect_timeout': 'PGCONNECT_TIMEOUT'}
    for key, setting in parse_qsl(uri.query):
        if key not in options:
            raise RuntimeError(f'unsupported backup connection option: {key}')
        env[options[key]] = setting
    return env


class Snapshot:
    """保持來源唯讀交易，讓 count 與 pg_dump 使用完全相同的 MVCC snapshot。"""
    def __init__(self, variable, snapshot=None):
        self.label = variable
        self.query_number = 0
        self.env = db_env(variable)
        self.env['PGCLIENTENCODING'] = 'UTF8'
        self.proc = subprocess.Popen([tool('psql'), '-XqAt', '-v', 'ON_ERROR_STOP=1',
                                      '-v', 'VERBOSITY=sqlstate'], env=self.env,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                     stderr=subprocess.PIPE, encoding='utf-8')
        imported = ''
        if snapshot is not None:
            if not re.fullmatch('[0-9A-Fa-f-]+', snapshot):
                raise ValueError('invalid exported snapshot')
            imported = f"set transaction snapshot '{snapshot}'; "
        self.query('begin isolation level repeatable read read only; ' + imported + 'select pg_export_snapshot();')
        self.snapshot = self.last

    def query(self, sql):
        self.query_number += 1
        self.proc.stdin.write(sql + '\n')
        self.proc.stdin.flush()
        self.last = self.proc.stdout.readline().strip()
        if not self.last:
            error = self.proc.stderr.read()
            state = re.search(r'ERROR:\s+([0-9A-Z]{5})\b', error)
            raise RuntimeError(f'read-only backup query failed ({self.label}, query {self.query_number})' +
                               (' (SQLSTATE ' + state[1] + ')' if state else '') +
                               '; credentials/data suppressed')
        return self.last

    def close(self):
        try:
            try:
                self.proc.stdin.write('rollback;\n')
                self.proc.stdin.close()
            except BrokenPipeError:
                pass
            self.proc.wait(timeout=10)
        finally:
            if self.proc.poll() is None:
                self.proc.kill()
                self.proc.wait()


def table_counts(sql):
    rows, columns, values = {}, {}, {}
    active = None
    for line in sql.splitlines():
        match = re.fullmatch(r'COPY public\.([a-z_0-9]+) \((.*)\) FROM stdin;', line)
        if match:
            active = match[1]
            if active in rows:
                raise ValueError('duplicate COPY section')
            rows[active], values[active] = 0, []
            columns[active] = match[2].split(', ')
        elif active:
            if line == r'\.':
                active = None
            else:
                rows[active] += 1
                values[active].append(line.split('\t'))
    if active or '-- PostgreSQL database dump complete' not in sql:
        raise ValueError('incomplete pg_dump')
    return rows, columns, values


def digest(data):
    return hashlib.sha256(data).hexdigest()


def check_counts(sql, expected):
    rows, _, _ = table_counts(sql)
    if rows != expected:
        raise ValueError('dump row counts differ from source snapshot')


def read_counts(source, tables):
    if not tables:
        return {}
    for name in tables:
        if not re.fullmatch('[a-z_0-9]+', name):
            raise ValueError('invalid table name')
    query = ' union all '.join(f"select '{t}' as name, count(*) as n from public.{t}" for t in tables)
    return json.loads(source.query(f'select json_object_agg(name,n) from ({query}) counts;'))


def audit_rls(source, tables):
    names = ','.join("'" + t + "'" for t in tables)
    unsafe = json.loads(source.query(f"""
        select coalesce(json_agg(c.relname),'[]'::json) from pg_class c
        where c.relnamespace='public'::regnamespace and c.relname in ({names})
        and (not has_table_privilege(c.oid,'SELECT') or (c.relrowsecurity and (
          not exists (select 1 from pg_policy p where p.polrelid=c.oid and p.polcmd in ('r','*')
            and p.polpermissive and pg_get_expr(p.polqual,p.polrelid)='true'
            and exists (select 1 from unnest(p.polroles) r where r=0 or pg_has_role(current_user,r,'USAGE')))
          or exists (select 1 from pg_policy p where p.polrelid=c.oid and p.polcmd in ('r','*')
            and not p.polpermissive and exists (select 1 from unnest(p.polroles) r
              where r=0 or pg_has_role(current_user,r,'USAGE'))))));
    """))
    if unsafe:
        raise RuntimeError('unverified SELECT/RLS coverage: ' + ', '.join(unsafe))


def read_material_index(directory):
    """每日檔案的清單。清單不見、壞掉或對不上檔案都回空的：下一份會重新存一份完整的，備份自己接回來。"""
    path = directory / MATERIAL_DIR / 'index.json'
    try:
        entries = json.loads(path.read_text())['files']
        for entry in entries:
            data = (directory / MATERIAL_DIR / entry['file']).read_bytes()
            if digest(data) != entry['sha256'] or len(data) != entry['bytes']:
                raise ValueError('digest mismatch')
        return entries
    except FileNotFoundError:
        return []
    except (ValueError, KeyError, TypeError, OSError) as error:
        print('Material events index is unusable, starting a new full copy: ' + type(error).__name__)
        return []


def export_material_events(source, directory, today, certificate):
    """把上一份之後有變動的 material_events 存成今天的檔案，回傳 (寫入清單, 給 manifest 的摘要)。

    第一次（或清單壞掉時）存整張表。同一天重跑時換掉當天那份，起點仍是前一天那份，不會漏列。"""
    entries = [entry for entry in read_material_index(directory) if entry['date'] != today]
    since = datetime.fromisoformat(entries[-1]['through']) - MATERIAL_OVERLAP if entries else None
    through = source.query("select to_json(now())#>>'{}';")
    condition = f"where updated_at >= '{since.isoformat()}'::timestamptz" if since else ''
    rows = json.loads(source.query(
        "select coalesce(to_json(array_agg(r)), '[]'::json) from (select " + ', '.join(MATERIAL_COLUMNS) +
        f' from public.{MATERIAL_EVENTS} {condition} order by announced_on, ticker, subject) r;'))
    encrypted = run([tool('openssl'), 'cms', '-encrypt', '-aes-256-gcm', '-binary', '-outform', 'DER', certificate],
                    data=gzip.compress(json.dumps(rows, ensure_ascii=False).encode()))
    name = today + '.json.gz.cms'
    entry = dict(date=today, file=name, sha256=digest(encrypted), bytes=len(encrypted), rows=len(rows),
                 since=since.isoformat() if since else None, through=through)
    entries.append(entry)
    index = (json.dumps(dict(schemaVersion=1, files=entries), ensure_ascii=False, indent=2) + '\n').encode()
    return {name: encrypted, 'index.json': index}, dict(file=name, sha256=entry['sha256'], chainFiles=len(entries))


def verify_material_chain(directory, material):
    """這份備份當時的每日檔案都還在、內容沒被改過，回傳到這份備份為止的清單。"""
    index = json.loads((directory / MATERIAL_DIR / 'index.json').read_text())['files']
    position = next((i for i, entry in enumerate(index) if entry['file'] == material['file']), None)
    if position is None or index[position]['sha256'] != material['sha256'] or position + 1 != material['chainFiles']:
        raise ValueError('material events chain does not match this backup')
    chain = index[:position + 1]
    for entry in chain:
        data = (directory / MATERIAL_DIR / entry['file']).read_bytes()
        if digest(data) != entry['sha256'] or len(data) != entry['bytes']:
            raise ValueError('material events file digest/size mismatch')
    return chain


def load_material_rows(directory, material):
    """解密每日檔案、依日期合併。同一則公告後面的版本才是最新的，鍵和資料表主鍵相同。"""
    key = os.environ.get('BACKUP_DECRYPT_KEY_FILE')
    if not key or not Path(key).is_file():
        raise ValueError('BACKUP_DECRYPT_KEY_FILE is required')
    merged = {}
    for entry in verify_material_chain(directory, material):
        decrypted = run([tool('openssl'), 'cms', '-decrypt', '-binary', '-inform', 'DER', '-inkey', key],
                        data=(directory / MATERIAL_DIR / entry['file']).read_bytes())
        for row in json.loads(gzip.decompress(decrypted)):
            merged[(row['ticker'], row['announced_on'], row['subject'])] = row
    return list(merged.values())


def copy_value(value):
    if value is None:
        return r'\N'
    for raw, escaped in (('\\', '\\\\'), ('\b', r'\b'), ('\f', r'\f'), ('\n', r'\n'),
                         ('\r', r'\r'), ('\t', r'\t'), ('\v', r'\v')):
        value = value.replace(raw, escaped)
    return value


def material_copy_sql(rows):
    lines = [f"COPY public.{MATERIAL_EVENTS} ({', '.join(MATERIAL_COLUMNS)}) FROM stdin;"]
    lines.extend('\t'.join(copy_value(row[column]) for column in MATERIAL_COLUMNS) for row in rows)
    lines.append(r'\.')
    return '\n'.join(lines) + '\n'


def prune(directory):
    files = sorted({p.name[:10] for p in directory.iterdir()
                    if re.fullmatch(r'\d{4}-\d{2}-\d{2}\.(?:sql\.gz(?:\.cms)?|backup\.cms)', p.name)}, reverse=True)
    keep = set(files[:5])
    for group, limit in ((lambda d: d.isocalendar()[:2], 4), (lambda d: (d.year, d.month), 6)):
        groups, added = set(), 0
        for path in files:
            key = group(date.fromisoformat(path))
            if key in groups:
                continue
            groups.add(key)
            if path not in keep and added < limit:
                keep.add(path)
                added += 1
    for path in set(files) - keep:
        for suffix in ('.sql.gz', '.sql.gz.cms', '.protected.cms', '.backup.cms', '.backup.json'):
            (directory / (path + suffix)).unlink(missing_ok=True)


def write_output(name, value):
    """把結果交給 GitHub Actions 後面的步驟（$GITHUB_OUTPUT）；不在 Actions 裡就什麼都不做。"""
    path = os.environ.get('GITHUB_OUTPUT')
    if path:
        with open(path, 'a', encoding='utf-8') as handle:
            handle.write(f'{name}={value}\n')


def cycle_start(now):
    """含 now 的收盤週期起點：最近一個不晚於 now 的台北 18:00，回傳 UTC（台灣沒有夏令時間）。"""
    local = now.astimezone(TAIPEI)
    start = local.replace(hour=CYCLE_HOUR, minute=0, second=0, microsecond=0)
    if local < start:
        start -= timedelta(days=1)
    return start.astimezone(timezone.utc)


def current_backup(directory, now=None):
    """本收盤週期內已完成、且通過 validate 的備份：(日期, None)；沒有就 (None, 原因)。

    只認日期最新的那一份清單。它壞了就當作沒有，不退回去相信更舊的檔案——
    寧可多備份一次，也不要讓每週還原測試挑到壞檔，或是壞檔蓋住「其實沒有備份」。
    不解密（Actions 上沒有私鑰）：和備份成功路徑最後那次 validate 是同一套驗證。"""
    now = now or datetime.now(timezone.utc)
    manifests = sorted(directory.glob('*.backup.json'), reverse=True)
    if not manifests:
        return None, 'no-manifest'
    try:
        manifest, _, _ = validate(manifests[0])
        created = datetime.fromisoformat(manifest['createdAt'])
        if created > now + timedelta(minutes=5):
            return None, 'future-timestamp'
        if created < cycle_start(now):
            return None, 'older-than-cycle'
        return manifest['date'], None
    except Exception as error:  # 任何驗證不了的狀況（含缺欄位、時間沒有時區）都等於沒有備份
        return None, 'invalid-' + type(error).__name__


def report_cycle(directory, now=None):
    """給 workflow 用：永遠 exit 0，結果寫進 fresh（true／false）。

    判斷不出來一律當作 false，也就是照常備份：多做一次的代價是約 4 MB，漏掉一次是沒有備份。"""
    try:
        found, reason = current_backup(directory, now)
    except Exception as error:
        found, reason = None, 'error-' + type(error).__name__
    if found:
        print('Current-cycle backup is valid: ' + found)
        write_output('date', found)
    else:
        print('No valid backup in the current cycle (' + reason + ')')
    write_output('fresh', 'true' if found else 'false')


def create(directory):
    # 全部必要設定先檢查，缺一個就不產出貌似完整的新備份。
    db_env('SUPABASE_PROTECTED_BACKUP_DB_URL')
    certificate = ROOT / 'scripts/backup-recipient.pem'
    if not certificate.is_file():
        raise RuntimeError('backup encryption certificate is missing')
    os.umask(0o077)
    directory.mkdir(parents=True, exist_ok=True)
    # 這一輪備份只讀一次日期：檔名、清單、內部匯出器與後面的遠端核對都用它。
    # 備份可能跨過午夜，任何地方再自己問一次「今天」都會對不上檔名。
    today = datetime.now(TAIPEI).date().isoformat()
    with tempfile.TemporaryDirectory(prefix='invest-backup-') as temporary, ExitStack() as stack:
        work = Path(temporary)
        public = Snapshot('SUPABASE_DB_URL')
        stack.callback(public.close)
        protected = Snapshot('SUPABASE_PROTECTED_BACKUP_DB_URL', public.snapshot)
        stack.callback(protected.close)
        tables = json.loads(public.query("""select coalesce(json_agg(c.relname order by c.relname),'[]'::json)
            from pg_class c where c.relnamespace='public'::regnamespace and c.relkind in ('r','p')
            and not exists(select 1 from pg_depend d where d.classid='pg_class'::regclass
              and d.objid=c.oid and d.deptype='e');"""))
        protected_tables = (*LEGACY_PROTECTED, *(name for name in (PERFORMANCE_VALUATIONS, STOCK_REVIEW) if name in tables),
                            *(name for name in ASSET_SNAPSHOTS if ASSET_SNAPSHOTS[-1] in tables and name in tables),
                            *(name for name in (ASSET_ACCOUNT_ARCHIVE,) if name in tables))
        public_tables = sorted(set(tables) - set(OMITTED + PRIVATE + protected_tables))
        audit_rls(public, public_tables + [MATERIAL_EVENTS])
        audit_rls(protected, protected_tables)
        public_counts = read_counts(public, public_tables)
        protected_counts = read_counts(protected, protected_tables)
        material_count = read_counts(public, [MATERIAL_EVENTS])[MATERIAL_EVENTS]
        # INVEST_BACKUP_DATE：內部匯出器用同一個日期命名，不自己再問一次 date（跨午夜會寫成隔天的檔名）。
        env = dict(os.environ, PG_DUMP=tool('pg_dump'), PSQL=tool('psql'),
                   PG_DUMP_SNAPSHOT=public.snapshot, TZ='Asia/Taipei', INVEST_BACKUP_INTERNAL='1',
                   INVEST_BACKUP_DATE=today)
        run(['bash', ROOT / 'scripts/backup-supabase.sh', work / 'public'], env=env)
        public_bytes = (work / 'public' / (today + '.sql.gz')).read_bytes()
        public_sql = gzip.decompress(public_bytes).decode()
        check_counts(public_sql, public_counts)
        protected_sql = run([tool('pg_dump'), '--data-only', '--no-owner', '--no-privileges',
                             '--enable-row-security', '--snapshot=' + protected.snapshot,
                             *['--table=public.' + t for t in protected_tables]], env=protected.env).decode()
        check_counts(protected_sql, protected_counts)
        refs = json.loads(protected.query("""select json_agg(json_build_object('table',c.conrelid::regclass::text,
            'column',a.attname)) from pg_constraint c join pg_attribute a
            on a.attrelid=c.conrelid and a.attnum=any(c.conkey)
            where c.contype='f' and c.confrelid=(select t.oid from pg_class t
              join pg_namespace n on n.oid=t.relnamespace where n.nspname='auth' and t.relname='users')
              and c.connamespace='public'::regnamespace;"""))
        _, columns, values = table_counts(protected_sql)
        identities = set()
        for ref in refs or []:
            table = ref['table'].removeprefix('public.')
            if table not in protected_tables:
                continue
            index = columns[table].index(ref['column'])
            for row in values[table]:
                if row[index] != r'\N':
                    identities.add(str(uuid.UUID(row[index])))
        # 函式定義也可能夾帶憑證：連原有原生 SQL 一起加密，不能只加密九張表。
        material_files, material = export_material_events(public, directory, today, certificate)
        material['rows'] = material_count
        payload = dict(schemaVersion=2, date=today, publicSql=public_sql, sql=protected_sql,
                       publicRows=public_counts, protectedRows=protected_counts,
                       authUserIds=sorted(identities))
        encrypted = run([tool('openssl'), 'cms', '-encrypt', '-aes-256-gcm', '-binary',
                         '-outform', 'DER', certificate], data=gzip.compress(json.dumps(payload).encode()))
        files = {today + '.backup.cms': encrypted}
        manifest = dict(schemaVersion=2, date=today, createdAt=datetime.now(timezone.utc).isoformat(),
                        publicRows=public_counts, protectedRows=protected_counts,
                        files={n:dict(sha256=digest(b), bytes=len(b)) for n,b in files.items()},
                        materialEvents=material,
                        omitted=list(OMITTED + PRIVATE), encryption='CMS AES-256-GCM')
        # 先完成所有匯出與檢查；manifest 最後替換，半套產物永遠不算成功。
        files[today + '.backup.json'] = (json.dumps(manifest, ensure_ascii=False, indent=2) + '\n').encode()
        (directory / MATERIAL_DIR).mkdir(exist_ok=True)
        for name, data in material_files.items():
            staged = work / ('material-' + name)
            staged.write_bytes(data)
            os.replace(staged, directory / MATERIAL_DIR / name)
        for name, data in files.items():
            staged = work / name
            staged.write_bytes(data)
            os.replace(staged, directory / name)
        prune(directory)
        print('Backup bundle complete: ' + today)
        print(json.dumps(dict(publicRows=public_counts, protectedRows=protected_counts)))
        # 後面「保存並核對遠端備份」用這個日期找檔案，不能自己再算一次。
        write_output('date', today)


def validate(path, max_age=None, decrypt=False):
    manifest = json.loads(path.read_text())
    if manifest.get('schemaVersion') != 2 or path.name != manifest['date'] + '.backup.json':
        raise ValueError('invalid backup manifest')
    if max_age is not None:
        age = datetime.now(timezone.utc) - datetime.fromisoformat(manifest['createdAt'])
        if age.total_seconds() < -300 or age.total_seconds() > max_age * 3600:
            raise ValueError('backup is stale or has a future timestamp')
    expected_names = {manifest['date'] + '.backup.cms'}
    if set(manifest['files']) != expected_names:
        raise ValueError('incomplete backup bundle')
    content = {}
    for name, info in manifest['files'].items():
        data = (path.parent / name).read_bytes()
        if digest(data) != info['sha256'] or len(data) != info['bytes']:
            raise ValueError('backup file digest/size mismatch')
        content[name] = data
    if set(manifest['protectedRows']) not in (set(LEGACY_PROTECTED), set(VALUATION_PROTECTED), set(REVIEW_PROTECTED),
                                             set(SNAPSHOT_PROTECTED), set(PROTECTED)):
        raise ValueError('protected table coverage mismatch')
    if manifest.get('materialEvents'):
        verify_material_chain(path.parent, manifest['materialEvents'])
    public_sql = None
    payload = None
    if decrypt:
        key = os.environ.get('BACKUP_DECRYPT_KEY_FILE')
        if not key or not Path(key).is_file():
            raise ValueError('BACKUP_DECRYPT_KEY_FILE is required')
        decrypted = run([tool('openssl'), 'cms', '-decrypt', '-binary', '-inform', 'DER',
                         '-inkey', key], data=content[manifest['date'] + '.backup.cms'])
        payload = json.loads(gzip.decompress(decrypted))
        if (payload.get('schemaVersion') != 2 or payload['date'] != manifest['date']
                or payload['publicRows'] != manifest['publicRows']
                or payload['protectedRows'] != manifest['protectedRows']):
            raise ValueError('encrypted backup/manifest pair mismatch')
        public_sql = payload['publicSql']
        check_counts(public_sql, manifest['publicRows'])
        for table in PRIVATE:
            if re.search(r'public\.' + table + r'\b', public_sql):
                raise ValueError('private table leaked into native dump')
        # 依這份備份當時的排除清單判斷：舊備份合法地含有 material_events，不能因為後來改了清單就驗不過。
        if set(table_counts(public_sql)[0]) & (set(manifest.get('omitted', OMITTED + PRIVATE)) | set(manifest['protectedRows'])):
            raise ValueError('excluded/protected rows leaked into native dump')
        check_counts(payload['sql'], manifest['protectedRows'])
    return manifest, public_sql, payload


def assemble_restore(public_sql, protected_sql):
    # 兩份 dump 必須按照 pg_dump 的 pre-data → data → post-data 順序合併。
    # 否則在已建立 OCR 通知 trigger 後 COPY，會誤呼叫隔離環境沒有的 Realtime。
    # 所有外鍵與 trigger 仍照原 SQL 建立、驗證，不能靠忽略錯誤或移除外鍵過關。
    post = re.search(r'^-- Name: .*; Type: (?:CONSTRAINT|FK CONSTRAINT|INDEX|INDEX ATTACH|TRIGGER|RULE|POLICY|ROW SECURITY|ACL|DEFAULT ACL);',
                     public_sql, re.MULTILINE)
    offset = post.start() if post else public_sql.index('-- PostgreSQL database dump complete')
    protected_sql = re.sub(r'^\\(?:un)?restrict[^\n]*\n', '', protected_sql, flags=re.MULTILINE)
    return public_sql[:offset] + '\n' + protected_sql + '\n' + public_sql[offset:]


def prepare_test(path, output):
    manifest, public_sql, payload = validate(path, 96, True)
    output.mkdir(parents=True, exist_ok=True, mode=0o700)
    data_sql = payload['sql']
    expected = manifest['publicRows'] | manifest['protectedRows']
    material = manifest.get('materialEvents')
    if material:
        rows = load_material_rows(path.parent, material)
        if len(rows) != material['rows']:
            raise ValueError('material events chain does not cover the source table')
        data_sql += '\n' + material_copy_sql(rows)
        expected = expected | {MATERIAL_EVENTS: material['rows']}
    (output / 'restore.sql').write_text(assemble_restore(public_sql, data_sql))
    # 僅供拋棄式測試：不備份 Auth 密碼／token，不假裝這些 UUID 能恢復正式登入。
    ids = [str(uuid.UUID(value)) for value in payload['authUserIds']]
    (output / 'auth-identities.sql').write_text('\n'.join(
        "insert into auth.users(id) values ('" + value + "');" for value in ids))
    checks = []
    for table, count in expected.items():
        if not re.fullmatch('[a-z_0-9]+', table) or type(count) is not int or count < 0:
            raise ValueError('invalid row-count manifest')
        checks.append(f"if (select count(*) from public.{table}) <> {count} then raise exception 'row count mismatch: {table}'; end if;")
    (output / 'verify.sql').write_text('do $$ begin\n' + '\n'.join(checks) + '\nend $$;\n')
    print('Prepared isolated restore for ' + manifest['date'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=('create', 'validate', 'prepare-test', 'cycle'))
    parser.add_argument('path', type=Path)
    parser.add_argument('--max-age-hours', type=float)
    parser.add_argument('--decrypt', action='store_true')
    parser.add_argument('--output', type=Path)
    args = parser.parse_args()
    if args.command == 'create':
        create(args.path)
    elif args.command == 'cycle':
        report_cycle(args.path)
    elif args.command == 'prepare-test':
        if not args.output:
            parser.error('--output is required')
        prepare_test(args.path, args.output)
    else:
        manifest, _, _ = validate(args.path, args.max_age_hours, args.decrypt)
        print('Verified backup bundle: ' + manifest['date'])


if __name__ == '__main__':
    try:
        main()
    except (RuntimeError, ValueError, KeyError, OSError) as error:
        print('Backup failed: ' + str(error) if isinstance(error, RuntimeError) else
              'Backup failed: invalid/missing backup input (' + type(error).__name__ + ')', file=sys.stderr)
        sys.exit(1)
