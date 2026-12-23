begin;

alter table public.asset_stock_review
    add column ocr_applied boolean not null default false;

-- The browser calls the RPC with a current, signed-in admin session. The RPC
-- remains SECURITY INVOKER, and these policies limit its table access.
grant select on public.asset_accounts, public.asset_holdings to authenticated;
grant update (updated_at) on public.asset_accounts to authenticated;
grant insert, delete on public.asset_holdings to authenticated;
grant update (ticker, name, quantity, cost, market_value, unrealized, source, sort_order, updated_at)
    on public.asset_holdings to authenticated;
grant insert on public.asset_stock_review to authenticated;
grant update (captured_at, holdings, reason, ocr_applied, comparison, summaries)
    on public.asset_stock_review to authenticated;

create policy "authenticated admin asset accounts"
on public.asset_accounts for all to authenticated
using (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
)
with check (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
);

create policy "authenticated admin asset holdings"
on public.asset_holdings for all to authenticated
using (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
)
with check (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
);

-- One transaction for the confirmed diff and all dates. The expected row versions
-- stop a draft from overwriting holdings changed since the browser loaded them.
create policy "authenticated admin OCR snapshot insert"
on public.asset_stock_review for insert to authenticated
with check (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
);

create policy "authenticated admin OCR snapshot update"
on public.asset_stock_review for update to authenticated
using (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
)
with check (
    (select auth.uid()) is not null
    and (select auth.jwt()->>'email') = 'admin@investment.local'
    and (select auth.jwt()->'app_metadata'->>'access_role') = 'admin'
    and (select public.site_session_is_current())
);

create function public.apply_asset_ocr_holdings(
    p_account_id uuid, p_effective_date date, p_through_date date,
    p_expected jsonb, p_changes jsonb
) returns void
language plpgsql security invoker set search_path = ''
as $$
declare
    saved_at timestamptz;
    today date := (statement_timestamp() at time zone 'Asia/Taipei')::date;
    positions jsonb;
begin
    if auth.uid() is null
        or (auth.jwt()->'app_metadata'->>'access_role') is distinct from 'admin'
        or (auth.jwt()->>'email') is distinct from 'admin@investment.local'
        or not public.site_session_is_current() then
        raise insufficient_privilege;
    end if;

    if p_effective_date is null or p_effective_date > today or not isfinite(p_effective_date)
        or p_through_date is distinct from today then
        raise sqlstate 'PT400' using message = 'asset_ocr_invalid_date';
    end if;

    perform 1 from public.asset_accounts where id = p_account_id for update;
    if not found then
        raise sqlstate 'PT404' using message = 'asset_ocr_account_missing';
    end if;
    perform 1 from public.asset_holdings where account_id = p_account_id order by id for update;

    if coalesce(jsonb_typeof(p_expected), '') <> 'array' or coalesce(jsonb_typeof(p_changes), '') <> 'array' then
        raise sqlstate 'PT400' using message = 'asset_ocr_invalid_changes';
    end if;

    if exists (
        select 1
        from (select id, updated_at from public.asset_holdings where account_id = p_account_id) h
        full join jsonb_to_recordset(p_expected) as e(id uuid, updated_at timestamptz) using (id)
        where h.id is null or e.id is null or h.updated_at is distinct from e.updated_at
    ) then
        raise sqlstate 'PT409' using message = 'asset_ocr_holdings_changed';
    end if;

    if exists (
        select 1
        from jsonb_to_recordset(p_changes) as c(id uuid, kind text, ticker text, sort_order int)
        left join public.asset_holdings h on h.id = c.id and h.account_id = p_account_id
        where c.id is null or c.kind is null or c.kind not in ('update', 'addition', 'removal', 'reorder')
            or (c.kind = 'addition') <> (h.id is null)
            or (c.kind in ('update', 'addition') and nullif(btrim(c.ticker), '') is null)
            or (c.kind <> 'removal' and c.sort_order is null)
        union all
        select 1 from jsonb_to_recordset(p_changes) as c(id uuid) group by c.id having count(*) > 1
    ) then
        raise sqlstate 'PT400' using message = 'asset_ocr_invalid_changes';
    end if;

    saved_at := clock_timestamp();
    update public.asset_holdings h
    set ticker = case when c.kind = 'update' then c.ticker else h.ticker end,
        name = case when c.kind = 'update' then c.name else h.name end,
        quantity = case when c.kind = 'update' then c.quantity else h.quantity end,
        cost = case when c.kind = 'update' then c.cost else h.cost end,
        market_value = case when c.kind = 'update' then null else h.market_value end,
        unrealized = case when c.kind = 'update' then null else h.unrealized end,
        source = case when c.kind = 'update' then 'ocr' else h.source end,
        sort_order = c.sort_order,
        updated_at = saved_at
    from jsonb_to_recordset(p_changes) as c(
        id uuid, kind text, ticker text, name text, quantity numeric, cost numeric, sort_order int)
    where h.account_id = p_account_id and h.id = c.id and c.kind in ('update', 'reorder');

    insert into public.asset_holdings (id, account_id, ticker, name, quantity, cost, source, sort_order, updated_at)
    select c.id, p_account_id, c.ticker, c.name, c.quantity, c.cost, 'ocr', c.sort_order, saved_at
    from jsonb_to_recordset(p_changes) as c(
        id uuid, kind text, ticker text, name text, quantity numeric, cost numeric, sort_order int)
    where c.kind = 'addition';

    delete from public.asset_holdings h
    using jsonb_to_recordset(p_changes) as c(id uuid, kind text)
    where h.account_id = p_account_id and h.id = c.id and c.kind = 'removal';

    -- Use the same position shape and grouping as StockReviewJournal.Normalize.
    select coalesce(jsonb_agg(to_jsonb(position) order by position.ticker collate "C"), '[]')
    into positions
    from (
        select upper(btrim(h.ticker)) as ticker, (array_agg(h.name order by h.id))[1] as name,
               case when count(h.quantity) = count(*) then sum(h.quantity) end as quantity,
               case when count(h.cost) = count(*) then sum(h.cost) end as cost
        from public.asset_holdings h
        where h.account_id = p_account_id and nullif(btrim(h.ticker), '') is not null
            and (h.quantity is null or h.quantity > 0)
        group by upper(btrim(h.ticker))
    ) position;

    insert into public.asset_stock_review
        (account_id, snapshot_date, captured_at, holdings, reason, ocr_applied)
    select p_account_id, p_effective_date + day_offset, saved_at, positions, coalesce((
        select prior.reason from public.asset_stock_review prior
        where prior.account_id = p_account_id and prior.snapshot_date <= p_effective_date + day_offset
            and prior.captured_at is not null
        order by prior.snapshot_date desc limit 1
    ), ''), true
    from generate_series(0, today - p_effective_date) as day_offset
    on conflict (account_id, snapshot_date) do update
    set captured_at = excluded.captured_at, holdings = excluded.holdings,
        reason = case when asset_stock_review.captured_at is null then excluded.reason else asset_stock_review.reason end,
        ocr_applied = true, comparison = null, summaries = null;

    update public.asset_accounts set updated_at = saved_at where id = p_account_id;
end;
$$;

revoke execute on function public.apply_asset_ocr_holdings(uuid, date, date, jsonb, jsonb)
    from public, anon, invest_writer, service_role;
grant execute on function public.apply_asset_ocr_holdings(uuid, date, date, jsonb, jsonb) to authenticated;

insert into public.schema_migrations (filename) values ('080_asset_ocr_effective_holdings.sql')
on conflict (filename) do nothing;
notify pgrst, 'reload schema';
commit;
