begin;

-- The authenticated notification panel shows when a visible valuation job was queued.
grant select (revision) on public.asset_snapshot_jobs to authenticated;

insert into public.schema_migrations(filename) values ('084_asset_snapshot_alert_revision.sql') on conflict do nothing;
notify pgrst, 'reload schema';
commit;
