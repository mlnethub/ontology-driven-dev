-- =====================================================================
-- 002 · 多租户 RLS
--
-- 边界模型（对齐 supabase-keycloak 栈的 007_org_tenancy）：
--   Keycloak Organization 成员
--     → token 的 organization claim
--     → current_tenant_id() 按 org id 查 tenants.keycloak_org_id
--     → 再要求 tenant_members 里有 (tenant_id, sub) 投影
--     → 任一环缺失返回 NULL，RLS 拒绝（不回落默认租户）
--
-- 运行时由 .NET 后端在每个事务里：
--   select set_config('request.jwt.claims', '<token claims + tenant_id>', true);
--   set local role authenticated;
-- 因此「能不能看到这行」由数据库判定，不靠应用层过滤。
--
-- 可重复执行。
-- =====================================================================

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
selected as (
  select case
    -- 显式 tenant_id（后端按 X-Tenant 头注入）必须命中 organization claim，否则 NULL
    when (select id from claim_tenant) is not null then
      case
        when exists (select 1 from org_ids o join claim_tenant c on c.id = o.id)
        then (select id from claim_tenant)
      end
    -- 没有显式 tenant_id：恰好一个 Org 时自动选中
    when (select count(*) from org_ids) = 1 then (select id from org_ids)
  end as id
)
select coalesce(
  -- Org → 租户映射，且本地成员投影必须存在（fail closed）
  (
    select t.id
    from techbase.tenants t
    join selected s on t.keycloak_org_id = s.id
    join claims c on true
    join techbase.tenant_members tm
      on tm.tenant_id = t.id
     and tm.subject   = c.jwt ->> 'sub'
  ),
  -- 没有 Org claim 时：显式 tenant_id 必须已有成员关系
  (
    select tm.tenant_id
    from techbase.tenant_members tm, claims c, claim_tenant ct
    where tm.subject   = c.jwt ->> 'sub'
      and tm.tenant_id = ct.id
      and not exists (select 1 from org_ids)
    limit 1
  ),
  -- 没有 Org claim、也没有显式 tenant_id：只有「该 subject 全局仅一条成员关系」才回落。
  -- 判据必须是成员关系总数 = 1；按 tenant_id 分组再 having count(*) = 1 恒成立，会随机选一个。
  (
    select (array_agg(tm.tenant_id))[1]
    from techbase.tenant_members tm, claims c
    where tm.subject = c.jwt ->> 'sub'
      and not exists (select 1 from org_ids)
      and (select id from claim_tenant) is null
    having count(*) = 1
  )
);
$$;

comment on function techbase.current_tenant_id() is
  '当前租户 id；解析不出（多 Org 未指定 / 未映射 / 无成员投影）时返回 NULL，由 RLS 拒绝';

-- 租户列表必须能跨租户读（多 Org 用户此时 current_tenant_id() 为 NULL），故走 SECURITY DEFINER
create or replace function techbase.my_tenants()
returns table (
  id                 uuid,
  code               text,
  name               text,
  keycloak_org_alias text,
  app_role           text
)
language sql
stable
security definer
set search_path = techbase, public, pg_temp
as $$
  select t.id, t.code, t.name, t.keycloak_org_alias, tm.app_role
  from techbase.tenants t
  join techbase.tenant_members tm on tm.tenant_id = t.id
  where tm.subject = (auth.jwt() ->> 'sub')
  order by t.code;
$$;

grant execute on function techbase.current_tenant_id() to authenticated, service_role;
grant execute on function techbase.my_tenants() to authenticated, service_role;

-- ---------- 逐表启用 RLS + 租户隔离策略 + 授权 ----------
-- tenants 自身按 id 判定，其余表按 tenant_id 判定。
alter table techbase.tenants enable row level security;

drop policy if exists tenants_isolation on techbase.tenants;
create policy tenants_isolation on techbase.tenants
  for all to authenticated
  using (id = techbase.current_tenant_id())
  with check (id = techbase.current_tenant_id());

grant select, insert, update, delete on techbase.tenants to authenticated;

do $$
declare
  t text;
begin
  foreach t in array array[
    'tenant_members',
    'sys_user', 'sys_role', 'sys_permission', 'sys_resource',
    'sys_user_role', 'sys_role_permission', 'sys_role_resource',
    'flow_definition', 'flow_instance', 'flow_task', 'flow_history',
    'audit_logs', 'customer_application',
    'ai_config', 'chat_sessions', 'chat_messages'
  ]
  loop
    execute format('alter table techbase.%I enable row level security', t);
    execute format('drop policy if exists %I on techbase.%I', t || '_isolation', t);
    execute format(
      'create policy %I on techbase.%I for all to authenticated '
      || 'using (tenant_id = techbase.current_tenant_id()) '
      || 'with check (tenant_id = techbase.current_tenant_id())',
      t || '_isolation', t);
    execute format('grant select, insert, update, delete on techbase.%I to authenticated', t);
  end loop;
end $$;

grant usage, select on all sequences in schema techbase to authenticated;
