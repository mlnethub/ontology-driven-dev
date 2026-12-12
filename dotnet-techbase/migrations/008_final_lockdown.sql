-- =====================================================================
-- 008_final_lockdown.sql —— 写面最终收口
--
-- 到这里为止，业务读写已经全部收口：
--   · 读：PostgREST（typed model + 过滤器）/ security_invoker 视图 / 读函数
--   · 写：只能调 techbase.fn_*（security definer，租户只认 current_tenant_id()）
--   · 管理路径（迁移、种子、租户解析、自动建档）走 Npgsql 管理连接（postgres），不受影响
--   · AI 只读 SQL 走独立 Npgsql 租户连接，守卫只放 SELECT，也不受影响
--
-- 本迁移把剩下的口子一次性收掉，并带断言：收完还留可写对象就直接失败。
--
-- 纪律（与 supabase-keycloak 一致）：
--   · 表级写权限从 authenticated / anon 撤销（含 truncate / references / trigger）
--   · 序列不再给调用方 USAGE —— 写都发生在 security definer 函数里（以 owner 身份）
--   · 函数默认 PUBLIC EXECUTE，必须 revoke 后只给 API 面白名单
--   · 迁移可重复执行，末尾 notify pgrst, 'reload schema'
--
-- 依赖：001–007 全部已应用。
-- =====================================================================

-- ---------- 1. 清掉开发期的临时探针 ----------
drop function if exists techbase.probe_request_context();

-- ---------- 2. 表：authenticated / anon 不再有任何写权限 ----------
do $$
declare
  r record;
begin
  for r in
    select c.oid::regclass as rel
    from pg_class c
    join pg_namespace n on n.oid = c.relnamespace
    where n.nspname = 'techbase'
      and c.relkind in ('r', 'p', 'v', 'm')
  loop
    execute format(
      'revoke insert, update, delete, truncate, references, trigger on %s from authenticated, anon',
      r.rel);
  end loop;
end;
$$;

-- 迁移记录表与业务无关，调用方连读都不需要。
-- 它由 MigrationRunner 在跑迁移之前自己建（不在任何迁移文件里），所以纯 SQL 重放时可能还不存在。
do $$
begin
  if to_regclass('techbase.schema_migrations') is not null then
    execute 'revoke all on techbase.schema_migrations from authenticated, anon';
  end if;
end;
$$;

-- ---------- 3. 序列：调用方不需要 USAGE ----------
do $$
declare
  r record;
begin
  for r in
    select c.oid::regclass as rel
    from pg_class c
    join pg_namespace n on n.oid = c.relnamespace
    where n.nspname = 'techbase'
      and c.relkind = 'S'
  loop
    execute format('revoke all on sequence %s from public, anon, authenticated', r.rel);
  end loop;
end;
$$;

-- ---------- 4. 函数：先全收，再按 API 面白名单放 ----------
do $$
declare
  r record;
begin
  for r in
    select p.oid::regprocedure as sig
    from pg_proc p
    join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'techbase'
  loop
    execute format('revoke all on function %s from public, anon, authenticated', r.sig);
  end loop;
end;
$$;

-- API 面白名单：只放 C#（HTTP / MCP / AI 能力）真正会调的函数 + RLS 需要的 current_tenant_id()。
-- 内部助手（fn_flow_apply_ops / fn_flow_project_status）只在其它 security definer 函数里被调用，
-- 以 owner 身份执行，不需要也不应该给调用方 EXECUTE。
do $$
declare
  r record;
begin
  for r in
    select p.oid::regprocedure as sig
    from pg_proc p
    join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'techbase'
      and p.proname = any (array[
        -- 身份与租户（RLS 策略按调用方角色求值，必须给 authenticated）
        'current_tenant_id', 'request_headers', 'request_tenant_hint', 'my_tenants',
        'fn_user_permissions',
        -- 系统管理域
        'fn_role_create', 'fn_role_update', 'fn_role_delete',
        'fn_role_assign_permissions', 'fn_role_assign_resources',
        'fn_user_create', 'fn_user_update', 'fn_user_delete',
        'fn_user_assign_roles', 'fn_user_reset_password',
        'fn_permission_create', 'fn_permission_update', 'fn_permission_delete',
        'fn_resource_create', 'fn_resource_update', 'fn_resource_delete',
        -- 流程域
        'fn_flow_definition_create', 'fn_flow_definition_update', 'fn_flow_definition_publish',
        'fn_flow_start', 'fn_flow_complete', 'fn_flow_return',
        'fn_flow_transfer', 'fn_flow_urge', 'fn_flow_terminate', 'fn_flow_assignee',
        -- 客户域
        'fn_customer_create_draft', 'fn_customer_update_draft',
        'fn_customer_submit', 'fn_customer_withdraw', 'fn_customer_sync_status',
        -- AI 与审计
        'fn_ai_config_upsert', 'fn_ai_session_create', 'fn_ai_message_append',
        'fn_audit_log'
      ])
  loop
    execute format('grant execute on function %s to authenticated', r.sig);
  end loop;
end;
$$;

-- service_role 仍然保留（运维 / 迁移用），显式补一遍，避免上面的全收把它带走
do $$
declare
  r record;
begin
  for r in
    select p.oid::regprocedure as sig
    from pg_proc p
    join pg_namespace n on n.oid = p.pronamespace
    where n.nspname = 'techbase'
      and p.proname = any (array[
        'current_tenant_id', 'request_headers', 'request_tenant_hint',
        'my_tenants', 'fn_user_permissions'
      ])
  loop
    execute format('grant execute on function %s to service_role', r.sig);
  end loop;
end;
$$;

-- ---------- 5. 断言：收完不许还有可写对象 ----------
do $$
declare
  v_bad text;
begin
  -- 5.1 表 / 视图：authenticated / anon / PUBLIC 不得持有任何写权限
  select string_agg(format('%s:%s', c.relname, a.privilege_type), ', ' order by c.relname, a.privilege_type)
    into v_bad
  from pg_class c
  join pg_namespace n on n.oid = c.relnamespace
  cross join lateral aclexplode(c.relacl) a
  where n.nspname = 'techbase'
    and c.relkind in ('r', 'p', 'v', 'm')
    and a.privilege_type in ('INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER')
    and (
      a.grantee = 0
      or a.grantee in (select oid from pg_roles where rolname in ('authenticated', 'anon'))
    );

  if v_bad is not null then
    raise exception '收口断言失败：仍有可写表/视图 %', v_bad;
  end if;

  -- 5.2 序列：authenticated / anon / PUBLIC 不得持有任何权限
  select string_agg(format('%s:%s', c.relname, a.privilege_type), ', ' order by c.relname)
    into v_bad
  from pg_class c
  join pg_namespace n on n.oid = c.relnamespace
  cross join lateral aclexplode(c.relacl) a
  where n.nspname = 'techbase'
    and c.relkind = 'S'
    and (
      a.grantee = 0
      or a.grantee in (select oid from pg_roles where rolname in ('authenticated', 'anon'))
    );

  if v_bad is not null then
    raise exception '收口断言失败：序列仍对调用方开放 %', v_bad;
  end if;

  -- 5.3 函数：PUBLIC / anon 不得有 EXECUTE；authenticated 只能有白名单里的
  select string_agg(format('%s(%s)', p.proname, a.privilege_type), ', ' order by p.proname)
    into v_bad
  from pg_proc p
  join pg_namespace n on n.oid = p.pronamespace
  cross join lateral aclexplode(p.proacl) a
  where n.nspname = 'techbase'
    and a.privilege_type = 'EXECUTE'
    and (
      a.grantee = 0
      or a.grantee in (select oid from pg_roles where rolname = 'anon')
    );

  if v_bad is not null then
    raise exception '收口断言失败：函数仍对 PUBLIC / anon 开放 EXECUTE %', v_bad;
  end if;

  select string_agg(p.proname, ', ' order by p.proname)
    into v_bad
  from pg_proc p
  join pg_namespace n on n.oid = p.pronamespace
  cross join lateral aclexplode(p.proacl) a
  join pg_roles r on r.oid = a.grantee
  where n.nspname = 'techbase'
    and a.privilege_type = 'EXECUTE'
    and r.rolname = 'authenticated'
    and p.proname <> all (array[
      'current_tenant_id', 'request_headers', 'request_tenant_hint', 'my_tenants',
      'fn_user_permissions',
      'fn_role_create', 'fn_role_update', 'fn_role_delete',
      'fn_role_assign_permissions', 'fn_role_assign_resources',
      'fn_user_create', 'fn_user_update', 'fn_user_delete',
      'fn_user_assign_roles', 'fn_user_reset_password',
      'fn_permission_create', 'fn_permission_update', 'fn_permission_delete',
      'fn_resource_create', 'fn_resource_update', 'fn_resource_delete',
      'fn_flow_definition_create', 'fn_flow_definition_update', 'fn_flow_definition_publish',
      'fn_flow_start', 'fn_flow_complete', 'fn_flow_return',
      'fn_flow_transfer', 'fn_flow_urge', 'fn_flow_terminate', 'fn_flow_assignee',
      'fn_customer_create_draft', 'fn_customer_update_draft',
      'fn_customer_submit', 'fn_customer_withdraw', 'fn_customer_sync_status',
      'fn_ai_config_upsert', 'fn_ai_session_create', 'fn_ai_message_append',
      'fn_audit_log'
    ]);

  if v_bad is not null then
    raise exception '收口断言失败：白名单之外的函数对 authenticated 开放 EXECUTE %', v_bad;
  end if;
end;
$$;

notify pgrst, 'reload schema';
