-- =====================================================================
-- 000 · Supabase 兼容层 + schema 引导
--
-- 目标：让同一套迁移既能跑在自托管 Supabase 的 Postgres 上，也能跑在
--       纯 PostgreSQL 16 上。做的事只有四件（全部幂等）：
--         1. 角色 anon / authenticated / service_role（Supabase 已有则跳过）
--         2. auth.jwt()（Supabase 已有则跳过，签名与官方一致）
--         3. 把当前连接角色加入 authenticated —— 运行时每个事务
--            SET LOCAL ROLE authenticated，让 RLS 成为真正的边界
--         4. 建独立 schema `techbase` 并授权 —— 业务对象全部落在这里，
--            与 Supabase 自带的 public / auth / storage 互不干扰
--
-- 可重复执行。
-- =====================================================================

do $$
begin
  if not exists (select 1 from pg_roles where rolname = 'authenticated') then
    create role authenticated nologin;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'anon') then
    create role anon nologin;
  end if;
  if not exists (select 1 from pg_roles where rolname = 'service_role') then
    create role service_role nologin bypassrls;
  end if;
end $$;

create schema if not exists auth;

-- Supabase 的 auth.jwt() 就是读 request.jwt.claims 这个 GUC。
-- 已存在则不覆盖，避免改动官方实现。
do $$
begin
  if to_regprocedure('auth.jwt()') is null then
    execute $fn$
      create function auth.jwt() returns jsonb
      language sql
      stable
      as $body$
        select coalesce(nullif(current_setting('request.jwt.claims', true), ''), '{}')::jsonb
      $body$
    $fn$;
  end if;
end $$;

grant usage on schema auth to authenticated, anon, service_role;
grant execute on function auth.jwt() to authenticated, anon, service_role;

-- ---------- 独立 schema `techbase` ----------
create schema if not exists techbase;

comment on schema techbase is
  'dotnet-techbase 业务对象；与 Supabase 自带的 public / auth / storage 隔离，PostgREST 只暴露这个 schema';

grant usage on schema techbase to authenticated, anon, service_role;

-- PostgREST 以 authenticator 连接后再 SET ROLE 到 token 里的角色；
-- 纯 PostgreSQL 上没有这个角色，跳过即可。
do $$
begin
  if exists (select 1 from pg_roles where rolname = 'authenticator') then
    execute 'grant usage on schema techbase to authenticator';
  end if;
end $$;

-- 应用连接用的登录角色必须是 authenticated 的成员。
-- 迁移用管理员连接执行，所以这里把「当前角色」纳入 authenticated。
do $$
begin
  execute format('grant authenticated to %I', current_user);
exception
  when others then
    raise notice 'grant authenticated to current_user 失败（可忽略）：%', sqlerrm;
end $$;
