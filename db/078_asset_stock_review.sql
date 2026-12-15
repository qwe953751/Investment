begin;

-- Private daily inventory, analyst notes, and C#-computed report summaries.
create table if not exists public.asset_stock_review (
    account_id uuid not null references public.asset_accounts(id) on delete restrict,
    snapshot_date date not null,
    captured_at timestamptz,
    holdings jsonb check (holdings is null or jsonb_typeof(holdings) = 'array'),
    reason text not null default '' check (length(reason) <= 120),
    note text check (length(note) <= 1000),
    imported boolean not null default false,
    comparison jsonb,
    summaries jsonb,
    primary key (account_id, snapshot_date),
    check ((captured_at is null) = (holdings is null))
);

alter table public.asset_stock_review enable row level security;
revoke all on public.asset_stock_review from public, anon, authenticated, service_role, invest_writer;
grant select, update (note, reason) on public.asset_stock_review to authenticated;
grant select, insert, update on public.asset_stock_review to invest_writer;
grant select on public.asset_stock_review to invest_backup_reader;

create policy "stock review Frank read" on public.asset_stock_review for select to authenticated using (
    (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
);
create policy "stock review Frank notes" on public.asset_stock_review for update to authenticated using (
    holdings is not null and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
) with check (
    holdings is not null and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
);
create policy "stock review job read" on public.asset_stock_review for select to invest_writer using (true);
create policy "stock review job insert" on public.asset_stock_review for insert to invest_writer with check (true);
create policy "stock review job update" on public.asset_stock_review for update to invest_writer using (true) with check (true);
create policy "protected backup read" on public.asset_stock_review for select to invest_backup_reader using (true);

insert into public.schema_migrations(filename) values ('078_asset_stock_review.sql')
on conflict (filename) do nothing;
notify pgrst, 'reload schema';
commit;
