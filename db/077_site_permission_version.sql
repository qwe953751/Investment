begin;

-- 初始版本承接既有工作階段。未來權限改版以獨立 migration 更新版本及登入時間界線。
create table public.site_permission_version (
    singleton boolean primary key default true check (singleton),
    version integer not null check (version > 0),
    login_after timestamptz not null
);
alter table public.site_permission_version enable row level security;
revoke all on public.site_permission_version from public, anon, authenticated, invest_writer, service_role;
insert into public.site_permission_version (version, login_after) values (1, '-infinity');
-- 版本與日期為非機密設定，讓既有備份帳號可讀這一列。
grant select on public.site_permission_version to invest_writer, invest_backup_reader;
create policy "backup reads site permission version" on public.site_permission_version
for select to invest_writer, invest_backup_reader using (true);

-- Supabase 續期沿用 session_id，因此比較 Auth 工作階段的建立時間。
create function public.site_session_is_current()
returns boolean
language sql stable security definer set search_path = ''
as $$
    select exists (
        select 1
        from auth.sessions s
        cross join public.site_permission_version v
        where s.id = nullif(auth.jwt()->>'session_id', '')::uuid
          and s.user_id = auth.uid()
          and s.created_at >= v.login_after
    );
$$;
revoke execute on function public.site_session_is_current() from public, anon, invest_writer, service_role;
grant execute on function public.site_session_is_current() to authenticated;

create function public.enforce_site_permission_version()
returns void
language plpgsql stable set search_path = ''
as $$
begin
    if auth.role() is distinct from 'authenticated'
       or auth.jwt()->'app_metadata'->>'access_role' = 'ocr_worker' then
        return;
    end if;
    if not public.site_session_is_current() then
        raise sqlstate 'PT409' using message = 'site_permission_version_changed';
    end if;
end;
$$;
revoke execute on function public.enforce_site_permission_version() from public, invest_writer;
grant execute on function public.enforce_site_permission_version() to anon, authenticated, service_role;

do $$
begin
    if exists (select 1 from pg_roles r, unnest(r.rolconfig) c
               where r.rolname = 'authenticator' and c like 'pgrst.db_pre_request=%') then
        raise exception 'Existing Data API pre-request hook must be composed explicitly';
    end if;
end;
$$;
alter role authenticator set pgrst.db_pre_request = 'public.enforce_site_permission_version';
notify pgrst, 'reload config';
notify pgrst, 'reload schema';

create policy "current site session for private Storage"
on storage.objects as restrictive for all to authenticated
using (bucket_id not in ('private-note-images', 'admin-bgm') or (select public.site_session_is_current()))
with check (bucket_id not in ('private-note-images', 'admin-bgm') or (select public.site_session_is_current()));

insert into public.schema_migrations (filename) values ('077_site_permission_version.sql')
on conflict (filename) do nothing;

commit;
