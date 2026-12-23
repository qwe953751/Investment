begin;

-- 一、財神登入可以把 OCR 結果存進「自己的」帳戶（擁有者為財神）。
-- db/080 只認 admin@investment.local；這裡另外加規則，不放寬 Frank 帳戶，也不動既有政策。
create function public.asset_ocr_account_allowed(p_account_id uuid)
returns boolean language sql stable security definer set search_path = '' as $$
    select auth.uid() is not null
        and (auth.jwt()->'app_metadata'->>'access_role') = 'admin'
        and public.site_session_is_current()
        and case auth.jwt()->>'email'
            when 'admin@investment.local' then true
            when 'fortune@investment.local' then exists (
                select 1 from public.asset_accounts a join public.asset_owners o on o.id = a.owner_id
                where a.id = p_account_id and o.name = '財神')
            else false
        end;
$$;
revoke execute on function public.asset_ocr_account_allowed(uuid) from public, anon;
grant execute on function public.asset_ocr_account_allowed(uuid) to authenticated;

create policy "fortune OCR accounts read" on public.asset_accounts for select to authenticated
using (public.asset_ocr_account_allowed(id));
create policy "fortune OCR accounts update" on public.asset_accounts for update to authenticated
using (public.asset_ocr_account_allowed(id)) with check (public.asset_ocr_account_allowed(id));
create policy "fortune OCR holdings" on public.asset_holdings for all to authenticated
using (public.asset_ocr_account_allowed(account_id)) with check (public.asset_ocr_account_allowed(account_id));
create policy "fortune OCR snapshot read" on public.asset_stock_review for select to authenticated
using (public.asset_ocr_account_allowed(account_id));
create policy "fortune OCR snapshot insert" on public.asset_stock_review for insert to authenticated
with check (public.asset_ocr_account_allowed(account_id));
create policy "fortune OCR snapshot update" on public.asset_stock_review for update to authenticated
using (public.asset_ocr_account_allowed(account_id)) with check (public.asset_ocr_account_allowed(account_id));

-- 只換掉 RPC 開頭的身分檢查，其餘內容沿用 db/080；找不到原本那段就整份中止。
do $migration$
declare
    -- db/080 由 Windows 套用，正式庫裡是 CRLF；先統一換行再比對。
    source text := replace(pg_get_functiondef('public.apply_asset_ocr_holdings(uuid,date,date,jsonb,jsonb)'::regprocedure), chr(13), '');
    guard constant text := $guard$if auth.uid() is null
        or (auth.jwt()->'app_metadata'->>'access_role') is distinct from 'admin'
        or (auth.jwt()->>'email') is distinct from 'admin@investment.local'
        or not public.site_session_is_current() then$guard$;
begin
    if position(replace(guard, chr(13), '') in source) = 0 then
        raise exception 'apply_asset_ocr_holdings 的身分檢查和 db/080 不同，請先核對。';
    end if;
    execute replace(source, replace(guard, chr(13), ''), 'if public.asset_ocr_account_allowed(p_account_id) is not true then');
end;
$migration$;

-- 二、AI（Claude／Codex）登入過期警報。Worker 每 30 分鐘回報一次登入狀態；
-- 連續兩次都是「已安裝但沒登入」才亮，重新登入後下一次回報自動解除。
-- site_alerts 是公開可讀，所以只寫作業系統，不寫電腦名稱。
create function public.ocr_agent_login_alert()
returns trigger language plpgsql security definer set search_path = '' as $$
declare
    machine text := case when new.platform ilike '%windows%' then 'Windows' when new.platform ilike '%macos%' then 'Mac' else 'OCR' end;
    alert_source text := 'AI 登入（' || machine || '）';
    expired text;
begin
    select string_agg(initcap(current.key), '、' order by current.key) into expired
    from jsonb_each(new.agent_status) current
    where current.value->>'installed' = 'true' and current.value->>'authenticated' = 'false'
        and old.agent_status->current.key->>'authenticated' = 'false';

    if expired is not null then
        update public.site_alerts set message = machine || ' 的 ' || expired || ' 登入已過期，AI OCR 少了備援；請在那台電腦重新登入，30 分鐘內會自動恢復。'
        where source = alert_source and resolved_at is null;
        if not found then
            insert into public.site_alerts (source, severity, message)
            values (alert_source, 'warning', machine || ' 的 ' || expired || ' 登入已過期，AI OCR 少了備援；請在那台電腦重新登入，30 分鐘內會自動恢復。');
        end if;
    elsif not exists (
        select 1 from jsonb_each(new.agent_status) current
        where current.value->>'installed' = 'true' and current.value->>'authenticated' = 'false') then
        update public.site_alerts set resolved_at = now() where source = alert_source and resolved_at is null;
    end if;
    return null;
exception when others then
    -- 警報寫不進去不能拖垮心跳與派工。
    raise warning 'ocr_agent_login_alert: %', sqlerrm;
    return null;
end;
$$;
revoke execute on function public.ocr_agent_login_alert() from public, anon, authenticated;

-- 只在狀態真的有回報時執行；last_seen_at 之類的更新不觸發。
create trigger ocr_agent_login_alert after update of last_heartbeat_at on public.ocr_workers
for each row execute function public.ocr_agent_login_alert();

insert into public.schema_migrations (filename) values ('081_fortune_ocr_and_agent_login_alert.sql')
on conflict (filename) do nothing;
notify pgrst, 'reload schema';
commit;
