-- Login accounts live in Supabase Auth, which may be shared with other personal
-- projects. Everything here is prefixed with __PREFIX__ and nothing is attached to
-- auth.users, so other projects keep working and their accounts gain no access.
--
-- Accounts have a role (owner, member) and a status (pending, active, disabled).
-- The first sign-in to this site files a pending request for an owner to approve.
-- Only active accounts may use the site. New data tables must add
-- (select __PREFIX__private.is_active()) to their RLS policies.
create table public.__PREFIX__members (
  user_id uuid primary key references auth.users(id) on delete cascade,
  display_name text not null check (char_length(display_name) between 1 and 40),
  role text not null default 'member' check (role in ('owner', 'member')),
  status text not null default 'pending' check (status in ('pending', 'active', 'disabled')),
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
alter table public.__PREFIX__members enable row level security;
-- No policies: the table is reached only through the functions below.
revoke all privileges on table public.__PREFIX__members from public, anon, authenticated;

-- Definer functions live outside the API schema. Each one checks the caller.
create schema __PREFIX__private;
revoke all on schema __PREFIX__private from public, anon, authenticated;
grant usage on schema __PREFIX__private to authenticated;

create function __PREFIX__private.is_active() returns boolean
language sql stable security definer set search_path = '' as $$
  select exists (select 1 from public.__PREFIX__members where user_id = auth.uid() and status = 'active');
$$;
create function __PREFIX__private.is_owner() returns boolean
language sql stable security definer set search_path = '' as $$
  select exists (select 1 from public.__PREFIX__members where user_id = auth.uid() and status = 'active' and role = 'owner');
$$;

-- Returns the caller's own access. The first call files a pending request.
create function __PREFIX__private.my_access()
returns table (display_name text, role text, status text)
language plpgsql security definer set search_path = '' as $$
begin
  if auth.uid() is null then raise exception 'authentication required' using errcode = '42501'; end if;
  if not exists (select 1 from public.__PREFIX__members m where m.user_id = auth.uid()) then
    insert into public.__PREFIX__members (user_id, display_name)
    select u.id, coalesce(nullif(left(split_part(u.email, '@', 1), 40), ''), '使用者')
    from auth.users u where u.id = auth.uid()
    on conflict (user_id) do nothing;
  end if;
  return query select m.display_name, m.role, m.status from public.__PREFIX__members m where m.user_id = auth.uid();
end;
$$;

create function __PREFIX__private.list_members()
returns table (user_id uuid, email text, display_name text, role text, status text, created_at timestamptz)
language plpgsql stable security definer set search_path = '' as $$
begin
  if not __PREFIX__private.is_owner() then raise exception 'owner required' using errcode = '42501'; end if;
  return query
    select m.user_id, u.email::text, m.display_name, m.role, m.status, m.created_at
    from public.__PREFIX__members m
    join auth.users u on u.id = m.user_id
    order by m.role = 'owner' desc, m.status = 'pending' desc, m.created_at;
end;
$$;

create function __PREFIX__private.update_member(target uuid, new_role text, new_status text) returns void
language plpgsql security definer set search_path = '' as $$
begin
  -- Serialize owner changes so two owners cannot demote each other at once.
  perform 1 from public.__PREFIX__members where role = 'owner' order by user_id for update;
  if not __PREFIX__private.is_owner() then raise exception 'owner required' using errcode = '42501'; end if;
  -- The caller stays an active owner, so at least one always remains.
  if target = auth.uid() then raise exception 'cannot change own access' using errcode = 'PT403'; end if;
  if new_role = 'owner' and new_status <> 'active' then
    raise exception 'owner must be active' using errcode = 'PT400';
  end if;
  update public.__PREFIX__members set role = new_role, status = new_status, updated_at = now() where user_id = target;
  if not found then raise exception 'member not found' using errcode = 'PT404'; end if;
end;
$$;

-- Setup only: run by the project administrator. No API role can execute it.
--   select __PREFIX__private.grant_owner('you@example.com', '你的名字');
create function __PREFIX__private.grant_owner(account_email text, name text) returns uuid
language plpgsql security definer set search_path = '' as $$
declare target uuid;
begin
  insert into public.__PREFIX__members as m (user_id, display_name, role, status)
  select u.id, name, 'owner', 'active' from auth.users u
  where lower(u.email) = lower(account_email) and u.email_confirmed_at is not null
  on conflict (user_id) do update set display_name = name, role = 'owner', status = 'active', updated_at = now()
  returning m.user_id into target;
  if target is null then raise exception 'no confirmed account for this email'; end if;
  return target;
end;
$$;

revoke execute on all functions in schema __PREFIX__private from public, anon, authenticated;
grant execute on function __PREFIX__private.is_active(), __PREFIX__private.is_owner(), __PREFIX__private.my_access(), __PREFIX__private.list_members(), __PREFIX__private.update_member(uuid, text, text) to authenticated;

create function public.__PREFIX__my_access() returns table (display_name text, role text, status text)
language sql security invoker set search_path = '' as $$ select * from __PREFIX__private.my_access(); $$;
create function public.__PREFIX__list_members()
returns table (user_id uuid, email text, display_name text, role text, status text, created_at timestamptz)
language sql stable security invoker set search_path = '' as $$ select * from __PREFIX__private.list_members(); $$;
create function public.__PREFIX__update_member(target uuid, new_role text, new_status text) returns void
language sql security invoker set search_path = '' as $$ select __PREFIX__private.update_member(target, new_role, new_status); $$;
revoke execute on function public.__PREFIX__my_access(), public.__PREFIX__list_members(), public.__PREFIX__update_member(uuid, text, text) from public, anon;
grant execute on function public.__PREFIX__my_access(), public.__PREFIX__list_members(), public.__PREFIX__update_member(uuid, text, text) to authenticated;
