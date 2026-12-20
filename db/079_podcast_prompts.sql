-- 股癌 YouTube AI 自動填寫使用的 Prompt 設定表：
-- 存在資料庫供跨裝置同步；「筆記 > 股癌 Prompt」頁籤讀取與編輯，
-- 每次執行「股癌」匯入表單的「AI 自動填寫」時由 Edge Function 與前端讀取已儲存內容。
--
-- 權限策略：
--   - 讀取：anon 與 authenticated 皆可讀（任何訪客皆可檢視頁籤內容）；invest_writer 可讀寫（支援備份與還原）。
--   - 寫入：僅限已登入最高權限帳號（app_metadata.access_role = 'admin'）可新增與更新，
--     與 podcast-youtube-analyze Edge Function 的管理員權限一致，防止訪客篡改 AI Prompt。

begin;

create table if not exists public.podcast_prompts (
    key         text primary key check (length(key) between 1 and 64),
    content     text not null check (length(trim(content)) > 0 and length(content) <= 4000),
    updated_at  timestamptz not null default now()
);

alter table public.podcast_prompts enable row level security;

revoke all on public.podcast_prompts from public, anon, authenticated, service_role, invest_writer;
grant select on public.podcast_prompts to anon, authenticated, invest_writer;
grant insert, update on public.podcast_prompts to authenticated, invest_writer;
grant all on public.podcast_prompts to service_role;

drop policy if exists "podcast prompts public read" on public.podcast_prompts;
drop policy if exists "podcast prompts admin insert" on public.podcast_prompts;
drop policy if exists "podcast prompts admin update" on public.podcast_prompts;
drop policy if exists "podcast prompts writer all" on public.podcast_prompts;

create policy "podcast prompts public read"
    on public.podcast_prompts
    for select
    to anon, authenticated
    using (true);

create policy "podcast prompts admin insert"
    on public.podcast_prompts
    for insert
    to authenticated
    with check ((select auth.jwt()->'app_metadata'->>'access_role') = 'admin');

create policy "podcast prompts admin update"
    on public.podcast_prompts
    for update
    to authenticated
    using ((select auth.jwt()->'app_metadata'->>'access_role') = 'admin')
    with check ((select auth.jwt()->'app_metadata'->>'access_role') = 'admin');

create policy "podcast prompts writer all"
    on public.podcast_prompts
    for all
    to invest_writer
    using (true)
    with check (true);

insert into public.podcast_prompts (key, content)
values (
    'gooaye',
    $prompt$你是一位專業的產業與投資研究員。請根據這份上傳的音訊來源，產出一份結構嚴謹、細節豐富的「深度解析報告」，請包含以下章節：

1. 【核心主題與市場背景】
   - 本集探討的主要市場現象或核心議題是什麼？

2. 【主要論點與邏輯推演】
   - 主講者提出了哪些關鍵觀點？
   - 支持這些觀點的事實、數據或產業邏輯為何？

3. 【具體產業、標的與操作思維】（若有提及）
   - 節目中具體提及的產業趨勢、個股/標的觀察與評價。
   - 主講者的部位配置邏輯、停損/停利思維或風險提示。

4. 【Q&A 精華整理】（若該集有聽眾問答）
   - 條列重要問題與主講者的核心回覆邏輯。

5. 【總結與行動啟示】
   - 提煉 3~5 點能應用於實際決策的核心啟示。$prompt$
)
on conflict (key) do nothing;

insert into public.schema_migrations (filename)
values ('079_podcast_prompts.sql')
on conflict (filename) do nothing;

notify pgrst, 'reload schema';

commit;
