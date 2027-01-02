-- 帳戶刪除前保留年度表所需的資料。既有帳戶沒有可靠的建立時間，保留 NULL。
begin;

alter table public.asset_accounts add column created_at timestamptz;
alter table public.asset_accounts alter column created_at set default now();

create table public.asset_account_archive (
    id uuid primary key,
    owner_id uuid not null references public.asset_owners (id) on delete cascade,
    name text not null,
    market text not null,
    broker text not null,
    sort_order integer not null,
    created_at timestamptz,
    deleted_at timestamptz not null,
    snapshots jsonb not null,
    annual_snapshots jsonb not null,
    valuations jsonb not null,
    cash_flows jsonb not null
);
create index asset_account_archive_by_owner on public.asset_account_archive (owner_id, sort_order, id);

alter table public.asset_account_archive enable row level security;
revoke all on public.asset_account_archive from public, anon, authenticated, service_role, invest_writer;
-- invest_writer 只需鎖表以備份結構。只有專用備份帳號能讀取全部封存資料列。
grant select on public.asset_account_archive to authenticated, invest_writer, invest_backup_reader;

-- 與資產日快照使用同一個身分範圍。原帳戶已刪除，改用擁有者確認財神的範圍。
create function public.asset_account_archive_allowed(p_owner_id uuid)
returns boolean language sql stable security definer set search_path = '' as $$
    select auth.uid() is not null
        and (auth.jwt()->'app_metadata'->>'access_role') = 'admin'
        and public.site_session_is_current()
        and case auth.jwt()->>'email'
            when 'admin@investment.local' then true
            when 'fortune@investment.local' then exists (
                select 1 from public.asset_owners o where o.id = p_owner_id and o.name = '財神')
            else false
        end;
$$;
revoke all on function public.asset_account_archive_allowed(uuid) from public, anon, authenticated, service_role;
grant execute on function public.asset_account_archive_allowed(uuid) to authenticated;

create policy "authenticated asset account archive" on public.asset_account_archive for select to authenticated
    using (public.asset_account_archive_allowed(owner_id));
create policy "protected backup read" on public.asset_account_archive for select to invest_backup_reader using (true);

create function public.archive_deleted_asset_account()
returns trigger language plpgsql security definer set search_path = '' as $$
begin
    -- 刪除整位使用者時，已封存的帳戶一併刪除，無須在連鎖刪除中新增封存。
    if not exists (select 1 from public.asset_owners where id = old.owner_id) then
        return old;
    end if;

    insert into public.asset_account_archive (
        id, owner_id, name, market, broker, sort_order, created_at, deleted_at,
        snapshots, annual_snapshots, valuations, cash_flows
    ) values (
        old.id, old.owner_id, old.name, old.market, old.broker, old.sort_order, old.created_at, statement_timestamp(),
        (select coalesce(jsonb_agg(to_jsonb(annual) order by annual.snapshot_date), '[]'::jsonb)
         from (
             select distinct on (extract(year from s.snapshot_date))
                 s.snapshot_date, s.total_value_twd, s.cash_twd, s.cost_twd, s.unrealized_twd, s.updated_at
             from public.asset_account_value_snapshots s where s.account_id = old.id
             order by extract(year from s.snapshot_date), s.snapshot_date desc
         ) annual),
        (select coalesce(jsonb_agg(jsonb_build_object('snapshot_year', s.snapshot_year,
            'total_assets_twd', s.total_assets_twd)), '[]'::jsonb)
         from public.asset_annual_snapshots s where s.account_id = old.id),
        (select coalesce(jsonb_agg(jsonb_build_object('valuation_date', v.valuation_date,
            'net_value_twd', v.net_value_twd)), '[]'::jsonb)
         from public.asset_performance_valuations v where v.account_id = old.id
           and extract(month from v.valuation_date) = 12 and extract(day from v.valuation_date) = 31),
        (select coalesce(jsonb_agg(jsonb_build_object('flow_date', f.flow_date, 'direction', f.direction,
            'amount', f.amount, 'currency', f.currency, 'amount_twd', f.amount_twd)), '[]'::jsonb)
         from public.asset_cash_flows f where f.account_id = old.id)
    );
    return old;
end;
$$;
revoke all on function public.archive_deleted_asset_account() from public, anon, authenticated, service_role;
create trigger archive_deleted_asset_account before delete on public.asset_accounts
    for each row execute function public.archive_deleted_asset_account();

insert into public.schema_migrations (filename) values ('087_asset_account_archive.sql') on conflict do nothing;
notify pgrst, 'reload schema';
commit;
