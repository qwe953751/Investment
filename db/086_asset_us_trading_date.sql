-- US accounts are dated by the US market day; Taiwan accounts keep the Taipei day.
begin;

create or replace function public.save_asset_holdings(
    p_account_id uuid, p_effective_date date, p_through_date date,
    p_expected jsonb, p_changes jsonb, p_source text, p_confirm_cash boolean
) returns void
language plpgsql security definer set search_path = ''
as $$
declare
    saved_at timestamptz;
    -- Holdings, snapshots and the review journal all use the account's own market date.
    today date := (statement_timestamp() at time zone case
        when (select market from public.asset_accounts where id = p_account_id) = '美股'
        then 'America/New_York' else 'Asia/Taipei' end)::date;
    positions jsonb;
    owner uuid;
    baseline jsonb;
begin
    if public.asset_ocr_account_allowed(p_account_id) is not true then
        raise insufficient_privilege;
    end if;
    if p_effective_date is null or p_through_date is null
        or not isfinite(p_effective_date) or not isfinite(p_through_date)
        or p_effective_date > p_through_date or p_through_date > today
        or p_through_date - p_effective_date > 366
        or p_source is null or p_source not in ('ocr', 'manual', 'manual_replace')
        or (p_source = 'manual' and p_effective_date <> today)
        or (p_source = 'manual_replace' and p_through_date <> today)
        or (p_through_date < today and p_changes <> '[]'::jsonb) then
        raise sqlstate 'PT400' using message = 'asset_ocr_invalid_date';
    end if;

    select owner_id into owner from public.asset_accounts where id = p_account_id;
    perform pg_advisory_xact_lock(hashtextextended(owner::text, 0));
    perform 1 from public.asset_accounts where id = p_account_id and owner_id = owner for update;
    if not found then
        raise sqlstate 'PT404' using message = 'asset_ocr_account_missing';
    end if;

    -- A confirmed complete-list replacement intentionally overwrites later dated lists.
    -- OCR retains the existing protection against overwriting a later position change.
    if p_source <> 'manual_replace' and p_effective_date < today then
        select holdings into baseline from public.asset_stock_review
        where account_id = p_account_id and snapshot_date <= p_effective_date and holdings is not null
        order by snapshot_date desc limit 1;
        if exists (
            select 1 from public.asset_stock_review
            where account_id = p_account_id and snapshot_date > p_effective_date
                and snapshot_date <= p_through_date and holdings is not null
                and holdings is distinct from baseline
        ) then
            raise sqlstate 'PT409' using message = 'asset_confirmed_holdings_after_effective_date';
        end if;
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
        source = case when c.kind = 'update' and p_source = 'ocr' then p_source else h.source end,
        sort_order = c.sort_order,
        updated_at = saved_at
    from jsonb_to_recordset(p_changes) as c(
        id uuid, kind text, ticker text, name text, quantity numeric, cost numeric, sort_order int)
    where h.account_id = p_account_id and h.id = c.id and c.kind in ('update', 'reorder');

    insert into public.asset_holdings (id, account_id, ticker, name, quantity, cost, source, sort_order, updated_at)
    select c.id, p_account_id, c.ticker, c.name, c.quantity, c.cost,
           case when p_source = 'ocr' then 'ocr' else 'manual' end, c.sort_order, saved_at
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
    from generate_series(0, p_through_date - p_effective_date) as day_offset
    on conflict (account_id, snapshot_date) do update
    set captured_at = excluded.captured_at, holdings = excluded.holdings,
        reason = case when asset_stock_review.captured_at is null then excluded.reason else asset_stock_review.reason end,
        ocr_applied = true, comparison = null, summaries = null;

    insert into public.asset_snapshot_jobs (account_id, snapshot_date, revision, market, holdings, cash_native, use_saved_cash)
    select p_account_id, r.snapshot_date, saved_at, a.market, r.holdings,
        case when r.snapshot_date = today then a.cash end,
        p_confirm_cash is true and r.snapshot_date < today
    from public.asset_stock_review r join public.asset_accounts a on a.id = r.account_id
    where r.account_id = p_account_id and r.snapshot_date between p_effective_date and p_through_date
    on conflict (account_id, snapshot_date) do update
    set revision = excluded.revision, market = excluded.market, holdings = excluded.holdings,
        cash_native = coalesce(excluded.cash_native, asset_snapshot_jobs.cash_native),
        use_saved_cash = excluded.use_saved_cash, status = 'pending', reason = null;

    if p_changes <> '[]'::jsonb then
        update public.asset_accounts set updated_at = saved_at where id = p_account_id;
    end if;
end;
$$;

insert into public.schema_migrations(filename) values ('086_asset_us_trading_date.sql') on conflict do nothing;
notify pgrst, 'reload schema';
commit;
