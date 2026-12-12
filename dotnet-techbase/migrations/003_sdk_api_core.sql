-- =====================================================================
-- 003 · PostgREST / Supabase SDK 数据访问核心
--
-- 业务路径改走 PostgREST 之后，数据库侧要补三件事：
--   1. 租户选择：token 里没有 tenant_id claim（那是后端 Npgsql 会话注入的），
--      改由请求头 X-Tenant 表达「这次请求用哪个账套」，并在这里做边界校验。
--   2. 读函数：PostgREST 表达不了的读（递归 CTE / 多表 JOIN）收成函数或视图。
--   3. 写函数：业务写全部收口成 SECURITY DEFINER 函数，表级写权限逐表收回。
--
-- 铁律（与 supabase-keycloak 财务栈一致）：
--   · 写函数 security definer + set search_path；租户一律取 current_tenant_id()，
--     不接受客户端传参；函数内显式按 tenant_id 过滤 —— 表 owner 是超级用户，
--     RLS 对它不生效，不显式过滤就是跨租户写。
--   · 读函数 / 视图用 invoker（security_invoker），让 RLS 继续兜底。
--   · 函数默认 PUBLIC EXECUTE，必须 revoke 后再显式 grant authenticated。
--   · 迁移末尾 notify pgrst, 'reload schema'。
--
-- 可重复执行。
-- =====================================================================

-- ---------- 1. 租户选择：请求头 X-Tenant ----------

-- PostgREST 把每个请求的请求头放进 request.headers（JSON，键全小写）。
-- Npgsql 会话没有这个 GUC，返回空对象，行为不变。
create or replace function techbase.request_headers()
returns jsonb
language sql
stable
as $$
  select coalesce(nullif(current_setting('request.headers', true), ''), '{}')::jsonb;
$$;

comment on function techbase.request_headers() is
  '当前请求的请求头（PostgREST 注入的 request.headers GUC）；非 PostgREST 连接返回 {}';

-- 显式选择的租户：请求头 x-tenant 可以是租户 id、租户 code 或 Keycloak Organization alias。
create or replace function techbase.request_tenant_hint()
returns table (id uuid, alias text)
language sql
stable
as $$
  select
    case
      when (h ->> 'x-tenant') ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
      then (h ->> 'x-tenant')::uuid
    end as id,
    lower(nullif(btrim(h ->> 'x-tenant'), '')) as alias
  from (select techbase.request_headers() as h) s
  where nullif(btrim(h ->> 'x-tenant'), '') is not null;
$$;

comment on function techbase.request_tenant_hint() is
  'X-Tenant 请求头解析出的租户选择；id 为 uuid 时按租户 id，alias 供 code / org alias 匹配';

-- 重写 current_tenant_id()：
--   显式选择（claim tenant_id 或 X-Tenant 头）→ 恰好一个 Organization → 全局唯一成员关系。
--   显式选择一律按「租户」解析（002 版把它当 org id 用，带 organization claim 时恒为 NULL），
--   校验仍然是两条硬边界：Organization claim 必须覆盖该租户、tenant_members 必须有投影。
--   任一环缺失返回 NULL，由 RLS 拒绝 —— 不回落默认账套。
create or replace function techbase.current_tenant_id()
returns uuid
language sql
stable
security definer
set search_path = techbase, public, pg_temp
as $$
with claims as (
  select auth.jwt() as jwt
),
org_ids as (
  select (value ->> 'id')::uuid as id
  from claims,
       jsonb_each(
         case
           when jsonb_typeof(jwt -> 'organization') = 'object' then jwt -> 'organization'
           else '{}'::jsonb
         end
       )
  where (value ->> 'id') ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
),
claim_tenant as (
  select case
    when (jwt ->> 'tenant_id') ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
    then (jwt ->> 'tenant_id')::uuid
  end as id
  from claims
),
hint as (
  select id, alias from techbase.request_tenant_hint()
),
selected as (
  select
    coalesce((select id from claim_tenant), (select id from hint)) as id,
    (select alias from hint) as alias
),
-- 显式选择（id 或 alias）落到具体租户行；没有显式选择时按「恰好一个 Org」选
explicit_tenant as (
  select t.id, t.keycloak_org_id
  from techbase.tenants t, selected s
  where s.id is not null and t.id = s.id
  union all
  select t.id, t.keycloak_org_id
  from techbase.tenants t, selected s
  where s.id is null and s.alias is not null
    and (lower(t.code) = s.alias or lower(t.keycloak_org_alias) = s.alias)
),
org_tenant as (
  select t.id, t.keycloak_org_id
  from techbase.tenants t, org_ids o
  where t.keycloak_org_id = o.id
    and (select id from selected) is null
    and (select alias from selected) is null
),
candidate as (
  select e.id, e.keycloak_org_id from explicit_tenant e
  union all
  select o.id, o.keycloak_org_id from org_tenant o
  where (select count(*) from org_ids) = 1
)
select coalesce(
  -- 候选租户 + 成员投影（fail closed）
  (
    select c.id
    from candidate c
    join claims cl on true
    join techbase.tenant_members tm
      on tm.tenant_id = c.id
     and tm.subject   = cl.jwt ->> 'sub'
    -- 有 Organization claim 时，候选租户必须由这些 Org 映射而来
    where not exists (select 1 from org_ids)
       or exists (select 1 from org_ids o where o.id = c.keycloak_org_id)
    limit 1
  ),
  -- 没有 Org claim、也没有任何显式选择：该 subject 全局只有一条成员关系才回落
  (
    select (array_agg(tm.tenant_id))[1]
    from techbase.tenant_members tm, claims cl
    where tm.subject = cl.jwt ->> 'sub'
      and not exists (select 1 from org_ids)
      and (select id from selected) is null
      and (select alias from selected) is null
    having count(*) = 1
  )
);
$$;

comment on function techbase.current_tenant_id() is
  '当前租户 id。解析顺序：tenant_id claim / X-Tenant 请求头 → 恰好一个 Organization → 全局唯一成员关系；'
  '必须同时满足「Organization claim 覆盖该租户」与「tenant_members 有投影」，否则返回 NULL 由 RLS 拒绝';

-- ---------- 2. 读函数 ----------

-- 用户 → 角色链（沿 parent_id 向上继承）→ 权限码；admin 通配在库里补 '*'。
-- 递归 CTE + 多表 JOIN，PostgREST 表达不了，故收成函数。
-- security definer：函数内已按 current_tenant_id() 限租户，调用方拿不到别家账套的数据。
create or replace function techbase.fn_user_permissions(p_user_id bigint)
returns table (
  role_ids         bigint[],
  role_codes       text[],
  permission_codes text[]
)
language sql
stable
security definer
set search_path = techbase, public, pg_temp
as $$
with recursive tid as (
  select techbase.current_tenant_id() as id
),
role_chain as (
  select r.id, r.code, r.parent_id
  from techbase.sys_role r
  join techbase.sys_user_role ur on ur.role_id = r.id
  join tid on r.tenant_id = tid.id
  where ur.user_id = p_user_id and r.status = 1
  union
  select p.id, p.code, p.parent_id
  from techbase.sys_role p
  join role_chain c on c.parent_id = p.id
  join tid on p.tenant_id = tid.id
  where p.status = 1 and c.parent_id <> 0
),
roles as (
  select distinct id, code from role_chain
),
perms as (
  select distinct p.code
  from techbase.sys_permission p
  join techbase.sys_role_permission rp on rp.permission_id = p.id
  join roles r on r.id = rp.role_id
  join tid on p.tenant_id = tid.id
  where p.status = 1
)
select
  coalesce((select array_agg(r.id order by r.id) from roles r), '{}'::bigint[]),
  coalesce((select array_agg(r.code::text order by r.id) from roles r), '{}'::text[]),
  coalesce((select array_agg(p.code::text order by p.code) from perms p), '{}'::text[])
  || case
       when exists (select 1 from roles r where lower(r.code) in ('admin', 'role-admin'))
       then array['*']::text[]
       else '{}'::text[]
     end;
$$;

comment on function techbase.fn_user_permissions(bigint) is
  '用户的角色 id / 角色 code / 权限码（含 admin 通配 *）；按 current_tenant_id() 限租户';

-- ---------- 3. 写函数：角色（RoleService） ----------

create or replace function techbase.fn_role_assign_permissions(
  p_id             bigint,
  p_permission_ids bigint[]
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid     uuid := techbase.current_tenant_id();
  v_missing text;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if not exists (select 1 from techbase.sys_role r where r.id = p_id and r.tenant_id = v_tid) then
    raise exception '角色不存在';
  end if;

  select string_agg(x.id::text, ', ' order by x.id)
    into v_missing
  from unnest(coalesce(p_permission_ids, '{}'::bigint[])) as x(id)
  where not exists (
    select 1 from techbase.sys_permission p where p.id = x.id and p.tenant_id = v_tid
  );

  if v_missing is not null then
    raise exception '权限不存在：%', v_missing;
  end if;

  delete from techbase.sys_role_permission where role_id = p_id and tenant_id = v_tid;

  insert into techbase.sys_role_permission (tenant_id, role_id, permission_id)
  select v_tid, p_id, x.id
  from unnest(coalesce(p_permission_ids, '{}'::bigint[])) as x(id)
  on conflict do nothing;
end;
$$;

create or replace function techbase.fn_role_assign_resources(
  p_id           bigint,
  p_resource_ids bigint[]
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid     uuid := techbase.current_tenant_id();
  v_missing text;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if not exists (select 1 from techbase.sys_role r where r.id = p_id and r.tenant_id = v_tid) then
    raise exception '角色不存在';
  end if;

  select string_agg(x.id::text, ', ' order by x.id)
    into v_missing
  from unnest(coalesce(p_resource_ids, '{}'::bigint[])) as x(id)
  where not exists (
    select 1 from techbase.sys_resource s where s.id = x.id and s.tenant_id = v_tid
  );

  if v_missing is not null then
    raise exception '资源不存在：%', v_missing;
  end if;

  delete from techbase.sys_role_resource where role_id = p_id and tenant_id = v_tid;

  insert into techbase.sys_role_resource (tenant_id, role_id, resource_id)
  select v_tid, p_id, x.id
  from unnest(coalesce(p_resource_ids, '{}'::bigint[])) as x(id)
  on conflict do nothing;
end;
$$;

create or replace function techbase.fn_role_create(
  p_name           varchar,
  p_code           varchar,
  p_parent_id      bigint,
  p_description    varchar,
  p_status         smallint,
  p_permission_ids bigint[],
  p_resource_ids   bigint[]
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid uuid := techbase.current_tenant_id();
  v_id  bigint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if coalesce(btrim(p_name), '') = '' then
    raise exception '角色名称不能为空';
  end if;

  if coalesce(btrim(p_code), '') = '' then
    raise exception '角色编码不能为空';
  end if;

  if exists (select 1 from techbase.sys_role r where r.tenant_id = v_tid and r.code = btrim(p_code)) then
    raise exception '角色编码已存在';
  end if;

  insert into techbase.sys_role (tenant_id, name, code, parent_id, description, status)
  values (v_tid, btrim(p_name), btrim(p_code), coalesce(p_parent_id, 0), p_description, coalesce(p_status, 1))
  returning id into v_id;

  if p_permission_ids is not null then
    perform techbase.fn_role_assign_permissions(v_id, p_permission_ids);
  end if;

  if p_resource_ids is not null then
    perform techbase.fn_role_assign_resources(v_id, p_resource_ids);
  end if;

  return v_id;
end;
$$;

create or replace function techbase.fn_role_update(
  p_id             bigint,
  p_name           varchar,
  p_parent_id      bigint,
  p_description    varchar,
  p_status         smallint,
  p_permission_ids bigint[],
  p_resource_ids   bigint[]
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid uuid := techbase.current_tenant_id();
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if not exists (select 1 from techbase.sys_role r where r.id = p_id and r.tenant_id = v_tid) then
    raise exception '角色不存在';
  end if;

  -- null 表示不更新（与原 coalesce 语义一致）
  update techbase.sys_role
     set name        = coalesce(p_name, name),
         parent_id   = coalesce(p_parent_id, parent_id),
         description = coalesce(p_description, description),
         status      = coalesce(p_status, status),
         updated_at  = now()
   where id = p_id and tenant_id = v_tid;

  -- 关联数组非 null 才整体替换
  if p_permission_ids is not null then
    perform techbase.fn_role_assign_permissions(p_id, p_permission_ids);
  end if;

  if p_resource_ids is not null then
    perform techbase.fn_role_assign_resources(p_id, p_resource_ids);
  end if;

  return p_id;
end;
$$;

create or replace function techbase.fn_role_delete(p_id bigint)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid  uuid := techbase.current_tenant_id();
  v_code varchar;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select r.code into v_code
  from techbase.sys_role r
  where r.id = p_id and r.tenant_id = v_tid;

  if v_code is null then
    raise exception '角色不存在';
  end if;

  if v_code = 'admin' then
    raise exception '内置角色 admin 不允许删除';
  end if;

  delete from techbase.sys_user_role       where role_id = p_id and tenant_id = v_tid;
  delete from techbase.sys_role_permission where role_id = p_id and tenant_id = v_tid;
  delete from techbase.sys_role_resource   where role_id = p_id and tenant_id = v_tid;
  delete from techbase.sys_role            where id = p_id and tenant_id = v_tid;
end;
$$;

-- ---------- 4. 授权：函数默认 PUBLIC EXECUTE，必须先收再放 ----------

revoke all on function techbase.request_headers() from public, anon;
revoke all on function techbase.request_tenant_hint() from public, anon;
revoke all on function techbase.current_tenant_id() from public, anon;
revoke all on function techbase.my_tenants() from public, anon;
revoke all on function techbase.fn_user_permissions(bigint) from public, anon;
revoke all on function techbase.fn_role_assign_permissions(bigint, bigint[]) from public, anon;
revoke all on function techbase.fn_role_assign_resources(bigint, bigint[]) from public, anon;
revoke all on function techbase.fn_role_create(varchar, varchar, bigint, varchar, smallint, bigint[], bigint[]) from public, anon;
revoke all on function techbase.fn_role_update(bigint, varchar, bigint, varchar, smallint, bigint[], bigint[]) from public, anon;
revoke all on function techbase.fn_role_delete(bigint) from public, anon;

grant execute on function techbase.request_headers() to authenticated, service_role;
grant execute on function techbase.request_tenant_hint() to authenticated, service_role;
grant execute on function techbase.current_tenant_id() to authenticated, service_role;
grant execute on function techbase.my_tenants() to authenticated, service_role;
grant execute on function techbase.fn_user_permissions(bigint) to authenticated, service_role;
grant execute on function techbase.fn_role_assign_permissions(bigint, bigint[]) to authenticated;
grant execute on function techbase.fn_role_assign_resources(bigint, bigint[]) to authenticated;
grant execute on function techbase.fn_role_create(varchar, varchar, bigint, varchar, smallint, bigint[], bigint[]) to authenticated;
grant execute on function techbase.fn_role_update(bigint, varchar, bigint, varchar, smallint, bigint[], bigint[]) to authenticated;
grant execute on function techbase.fn_role_delete(bigint) to authenticated;

-- ---------- 5. 定向收口：角色三张表不再接受 authenticated 直接写 ----------
-- 只收已经函数化的表；其余表等对应服务迁完再收（否则未迁移的 Npgsql 租户会话会写不进去）。

revoke insert, update, delete on techbase.sys_role            from authenticated, anon;
revoke insert, update, delete on techbase.sys_role_permission from authenticated, anon;
revoke insert, update, delete on techbase.sys_role_resource   from authenticated, anon;

notify pgrst, 'reload schema';
