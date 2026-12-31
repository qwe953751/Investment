-- Apply after the published dashboard switches to JWT reads and server-side writes.
begin;

revoke all on public.asset_account_value_snapshots, public.asset_value_snapshots from public, anon;
drop policy "public read" on public.asset_account_value_snapshots;
drop policy "public insert" on public.asset_account_value_snapshots;
drop policy "public update" on public.asset_account_value_snapshots;
drop policy "public delete" on public.asset_account_value_snapshots;
drop policy "public read" on public.asset_value_snapshots;
drop policy "public insert" on public.asset_value_snapshots;
drop policy "public update" on public.asset_value_snapshots;
drop policy "public delete" on public.asset_value_snapshots;

-- Portfolio viewers keep the legacy holdings read path. Mutations go through the versioned RPC.
revoke insert, update, delete on public.asset_holdings from anon, authenticated;
revoke update (ticker, name, quantity, cost, market_value, unrealized, source, sort_order, updated_at)
    on public.asset_holdings from authenticated;
drop policy "public write" on public.asset_holdings;
revoke insert on public.asset_stock_review from authenticated;
revoke update (captured_at, holdings, ocr_applied, comparison, summaries)
    on public.asset_stock_review from authenticated;

insert into public.schema_migrations(filename) values ('083_asset_snapshot_authenticated_only.sql') on conflict do nothing;
notify pgrst, 'reload schema';
commit;
