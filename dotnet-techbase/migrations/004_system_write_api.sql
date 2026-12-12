-- =====================================================================
-- 004 · 系统管理写 API（用户 / 权限 / 资源）
--
-- 用户 / 权限 / 资源三个服务的数据访问从 Npgsql 手写 SQL 切到 PostgREST：
--   · 读：SDK Table<T>() + 过滤器（列表 / 关键字 / 批量关联），PostgREST 能表达
--     的就不开函数；用户→角色这类 JOIN 用「批量 in 过滤 + C# 组装」取回。
--   · 写：全部收口成 SQL 函数 + RPC。多表写（主体 + 关联）必须原子，而 PostgREST
--     每次 RPC 独立提交、跨调用没有事务，所以一个业务动作只能落在一个函数里。
--
-- 铁律（与 003 一致）：
--   · 写函数 security definer + set search_path；租户一律取 current_tenant_id()，
--     不接受客户端传 tenant_id；函数内显式按 tenant_id 过滤 —— 表 owner 是超级用户，
--     RLS 对它不生效，不显式过滤就是跨租户写。
--   · 业务校验用 raise exception，文案与原 C# BusinessException 逐字一致；
--     PostgrestErrors 把 SQLSTATE P0001 映射回 BusinessException。
--   · 参数用具名参数（不收单个 jsonb）。
--   · 函数默认 PUBLIC EXECUTE，必须 revoke 后再显式 grant authenticated。
--   · 迁移末尾 notify pgrst, 'reload schema'。
--
-- 可重复执行。
-- =====================================================================

-- ---------- 1. 写函数：用户 ----------

-- 新增用户：用户名租户内唯一；密码哈希由 C# 算好传进来（库里不存明文）。
-- 角色关联在同一个函数里落库 —— 主体与关联必须原子。
create or replace function techbase.fn_user_create(
  p_username      varchar,
  p_password_hash varchar,
  p_real_name     varchar,
  p_email         varchar,
  p_phone         varchar,
  p_actor_type    varchar,
  p_department_id bigint,
  p_status        smallint,
  p_role_ids      bigint[]
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid      uuid := techbase.current_tenant_id();
  v_username varchar;
  v_id       bigint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  v_username := btrim(coalesce(p_username, ''));
  if v_username = '' then
    raise exception '用户名不能为空';
  end if;

  if exists (
    select 1 from techbase.sys_user u
    where u.tenant_id = v_tid and u.username = v_username
  ) then
    raise exception '用户名已存在';
  end if;

  insert into techbase.sys_user
    (tenant_id, username, password_hash, real_name, email, phone, actor_type, department_id, status)
  values
    (v_tid, v_username, p_password_hash, p_real_name, p_email, p_phone,
     coalesce(nullif(btrim(p_actor_type), ''), 'HUMAN'), p_department_id, coalesce(p_status, 1))
  returning id into v_id;

  if p_role_ids is not null then
    perform techbase.fn_user_assign_roles(v_id, p_role_ids);
  end if;

  return v_id;
end;
$$;

comment on function techbase.fn_user_create(varchar, varchar, varchar, varchar, varchar, varchar, bigint, smallint, bigint[]) is
  '新增用户：用户名租户内唯一；p_role_ids 非 null 时在同函数内写角色关联';

-- 整体替换用户的角色关联：先清后建，与原「delete + 逐条 insert」语义一致。
create or replace function techbase.fn_user_assign_roles(
  p_id       bigint,
  p_role_ids bigint[]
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

  if not exists (
    select 1 from techbase.sys_user u where u.id = p_id and u.tenant_id = v_tid
  ) then
    raise exception '用户不存在';
  end if;

  select string_agg(x.id::text, ', ' order by x.id)
    into v_missing
  from unnest(coalesce(p_role_ids, '{}'::bigint[])) as x(id)
  where not exists (
    select 1 from techbase.sys_role r where r.id = x.id and r.tenant_id = v_tid
  );

  if v_missing is not null then
    raise exception '角色不存在：%', v_missing;
  end if;

  delete from techbase.sys_user_role where user_id = p_id and tenant_id = v_tid;

  insert into techbase.sys_user_role (tenant_id, user_id, role_id)
  select v_tid, p_id, x.id
  from unnest(coalesce(p_role_ids, '{}'::bigint[])) as x(id)
  on conflict do nothing;
end;
$$;

comment on function techbase.fn_user_assign_roles(bigint, bigint[]) is
  '整体替换用户角色关联：角色必须属于当前租户，否则报「角色不存在」';

-- 更新用户：null 字段不动（coalesce 语义）；p_role_ids 非 null 才整体替换角色关联。
create or replace function techbase.fn_user_update(
  p_id             bigint,
  p_real_name      varchar,
  p_email          varchar,
  p_phone          varchar,
  p_actor_type     varchar,
  p_department_id  bigint,
  p_status         smallint,
  p_role_ids       bigint[]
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

  if not exists (
    select 1 from techbase.sys_user u where u.id = p_id and u.tenant_id = v_tid
  ) then
    raise exception '用户不存在';
  end if;

  update techbase.sys_user
     set real_name     = coalesce(p_real_name, real_name),
         email         = coalesce(p_email, email),
         phone         = coalesce(p_phone, phone),
         actor_type    = coalesce(p_actor_type, actor_type),
         department_id = coalesce(p_department_id, department_id),
         status        = coalesce(p_status, status),
         updated_at    = now()
   where id = p_id and tenant_id = v_tid;

  if p_role_ids is not null then
    perform techbase.fn_user_assign_roles(p_id, p_role_ids);
  end if;

  return p_id;
end;
$$;

comment on function techbase.fn_user_update(bigint, varchar, varchar, varchar, varchar, bigint, smallint, bigint[]) is
  '更新用户：null 字段不动；p_role_ids 非 null 时整体替换角色关联';

-- 删除用户：内置 admin 账号禁止删除；先清角色关联再删主体（同一函数内原子）。
create or replace function techbase.fn_user_delete(p_id bigint)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid      uuid := techbase.current_tenant_id();
  v_username varchar;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select u.username into v_username
  from techbase.sys_user u
  where u.id = p_id and u.tenant_id = v_tid;

  if v_username is null then
    raise exception '用户不存在';
  end if;

  if v_username = 'admin' then
    raise exception '系统管理员账号不可删除';
  end if;

  delete from techbase.sys_user_role where user_id = p_id and tenant_id = v_tid;
  delete from techbase.sys_user       where id = p_id      and tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_user_delete(bigint) is
  '删除用户：内置 admin 账号禁止删除；先清 sys_user_role 再删主体';

-- 重置密码：只写哈希（C# 侧 PasswordHasher 算好）。
create or replace function techbase.fn_user_reset_password(
  p_id            bigint,
  p_password_hash varchar
)
returns void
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

  if not exists (
    select 1 from techbase.sys_user u where u.id = p_id and u.tenant_id = v_tid
  ) then
    raise exception '用户不存在';
  end if;

  update techbase.sys_user
     set password_hash = p_password_hash,
         updated_at    = now()
   where id = p_id and tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_user_reset_password(bigint, varchar) is
  '重置用户密码：只落哈希';

-- ---------- 2. 写函数：权限 ----------

-- 新增权限：编码租户内唯一；CUSTOM 数据范围必须给 abac_condition。
create or replace function techbase.fn_permission_create(
  p_code           varchar,
  p_name           varchar,
  p_target_type    varchar,
  p_target_ref     varchar,
  p_data_scope     varchar,
  p_abac_condition varchar,
  p_status         smallint
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid      uuid := techbase.current_tenant_id();
  v_code     varchar;
  v_name     varchar;
  v_type     varchar;
  v_ref      varchar;
  v_scope    varchar;
  v_id       bigint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  v_code := btrim(coalesce(p_code, ''));
  if v_code = '' then
    raise exception '权限编码不能为空';
  end if;

  v_name := btrim(coalesce(p_name, ''));
  if v_name = '' then
    raise exception '权限名称不能为空';
  end if;

  v_type := btrim(coalesce(p_target_type, ''));
  if v_type = '' then
    raise exception '目标类型不能为空';
  end if;

  v_ref := btrim(coalesce(p_target_ref, ''));
  if v_ref = '' then
    raise exception '目标引用不能为空';
  end if;

  if exists (
    select 1 from techbase.sys_permission p
    where p.tenant_id = v_tid and p.code = v_code
  ) then
    raise exception '权限编码已存在';
  end if;

  v_scope := coalesce(nullif(btrim(p_data_scope), ''), 'ALL');
  if upper(v_scope) = 'CUSTOM' and nullif(btrim(coalesce(p_abac_condition, '')), '') is null then
    raise exception 'CUSTOM 数据范围必须填写 abac_condition';
  end if;

  insert into techbase.sys_permission
    (tenant_id, code, name, target_type, target_ref, data_scope, abac_condition, status)
  values
    (v_tid, v_code, v_name, v_type, v_ref, v_scope, p_abac_condition, coalesce(p_status, 1))
  returning id into v_id;

  return v_id;
end;
$$;

comment on function techbase.fn_permission_create(varchar, varchar, varchar, varchar, varchar, varchar, smallint) is
  '新增权限：编码租户内唯一；CUSTOM 数据范围必须给 abac_condition';

-- 更新权限：null 字段不动（coalesce 语义）；生效后的数据范围是 CUSTOM 时仍要求 abac_condition 非空。
create or replace function techbase.fn_permission_update(
  p_id             bigint,
  p_name           varchar,
  p_target_type    varchar,
  p_target_ref     varchar,
  p_data_scope     varchar,
  p_abac_condition varchar,
  p_status         smallint
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid   uuid := techbase.current_tenant_id();
  v_scope varchar;
  v_abac  varchar;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select p.data_scope, p.abac_condition into v_scope, v_abac
  from techbase.sys_permission p
  where p.id = p_id and p.tenant_id = v_tid;

  if not found then
    raise exception '权限不存在';
  end if;

  -- 生效后的数据范围与条件（null 表示沿用库里现值）
  v_scope := coalesce(p_data_scope, v_scope);
  v_abac  := coalesce(p_abac_condition, v_abac);
  if upper(coalesce(v_scope, '')) = 'CUSTOM' and nullif(btrim(coalesce(v_abac, '')), '') is null then
    raise exception 'CUSTOM 数据范围必须填写 abac_condition';
  end if;

  update techbase.sys_permission
     set name           = coalesce(p_name, name),
         target_type    = coalesce(p_target_type, target_type),
         target_ref     = coalesce(p_target_ref, target_ref),
         data_scope     = coalesce(p_data_scope, data_scope),
         abac_condition = coalesce(p_abac_condition, abac_condition),
         status         = coalesce(p_status, status)
   where id = p_id and tenant_id = v_tid;

  return p_id;
end;
$$;

comment on function techbase.fn_permission_update(bigint, varchar, varchar, varchar, varchar, varchar, smallint) is
  '更新权限：null 字段不动；编码不可改；生效后 CUSTOM 数据范围仍要求 abac_condition';

-- 删除权限：先清角色关联再删主体。
create or replace function techbase.fn_permission_delete(p_id bigint)
returns void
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

  if not exists (
    select 1 from techbase.sys_permission p where p.id = p_id and p.tenant_id = v_tid
  ) then
    raise exception '权限不存在';
  end if;

  delete from techbase.sys_role_permission where permission_id = p_id and tenant_id = v_tid;
  delete from techbase.sys_permission        where id = p_id            and tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_permission_delete(bigint) is
  '删除权限：先清 sys_role_permission 再删主体';

-- ---------- 3. 写函数：资源 ----------

-- 新增资源：编码租户内唯一；MENU 必须有 path，BUTTON / API 必须有 permission_code。
create or replace function techbase.fn_resource_create(
  p_code           varchar,
  p_name           varchar,
  p_type           varchar,
  p_parent_id      bigint,
  p_permission_code varchar,
  p_path           varchar,
  p_component      varchar,
  p_icon           varchar,
  p_http_method    varchar,
  p_sort_order     integer,
  p_status         smallint
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid   uuid := techbase.current_tenant_id();
  v_code  varchar;
  v_name  varchar;
  v_type  varchar;
  v_id    bigint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  v_code := btrim(coalesce(p_code, ''));
  if v_code = '' then
    raise exception '资源编码不能为空';
  end if;

  v_name := btrim(coalesce(p_name, ''));
  if v_name = '' then
    raise exception '资源名称不能为空';
  end if;

  v_type := btrim(coalesce(p_type, ''));
  if v_type = '' then
    raise exception '资源类型不能为空';
  end if;

  if exists (
    select 1 from techbase.sys_resource r
    where r.tenant_id = v_tid and r.code = v_code
  ) then
    raise exception '资源编码已存在';
  end if;

  if upper(v_type) = 'MENU' and nullif(btrim(coalesce(p_path, '')), '') is null then
    raise exception 'MENU 必须配置 path';
  end if;

  if upper(v_type) in ('BUTTON', 'API')
     and nullif(btrim(coalesce(p_permission_code, '')), '') is null then
    raise exception 'BUTTON/API 必须配置 permission_code';
  end if;

  insert into techbase.sys_resource
    (tenant_id, parent_id, name, code, permission_code, type, path, component, icon, http_method, sort_order, status)
  values
    (v_tid, coalesce(p_parent_id, 0), v_name, v_code, p_permission_code, v_type, p_path,
     p_component, p_icon, p_http_method, coalesce(p_sort_order, 0), coalesce(p_status, 1))
  returning id into v_id;

  return v_id;
end;
$$;

comment on function techbase.fn_resource_create(varchar, varchar, varchar, bigint, varchar, varchar, varchar, varchar, varchar, integer, smallint) is
  '新增资源：编码租户内唯一；MENU 必须有 path，BUTTON/API 必须有 permission_code';

-- 更新资源：null 字段不动（coalesce 语义）。
create or replace function techbase.fn_resource_update(
  p_id              bigint,
  p_parent_id       bigint,
  p_name            varchar,
  p_permission_code varchar,
  p_type            varchar,
  p_path            varchar,
  p_component       varchar,
  p_icon            varchar,
  p_http_method     varchar,
  p_sort_order      integer,
  p_status          smallint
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

  if not exists (
    select 1 from techbase.sys_resource r where r.id = p_id and r.tenant_id = v_tid
  ) then
    raise exception '资源不存在';
  end if;

  update techbase.sys_resource
     set parent_id       = coalesce(p_parent_id, parent_id),
         name            = coalesce(p_name, name),
         permission_code = coalesce(p_permission_code, permission_code),
         type            = coalesce(p_type, type),
         path            = coalesce(p_path, path),
         component       = coalesce(p_component, component),
         icon            = coalesce(p_icon, icon),
         http_method     = coalesce(p_http_method, http_method),
         sort_order      = coalesce(p_sort_order, sort_order),
         status          = coalesce(p_status, status),
         updated_at      = now()
   where id = p_id and tenant_id = v_tid;

  return p_id;
end;
$$;

comment on function techbase.fn_resource_update(bigint, bigint, varchar, varchar, varchar, varchar, varchar, varchar, varchar, integer, smallint) is
  '更新资源：null 字段不动；编码不可改';

-- 删除资源：连同直接子级（一层，不递归）一起删，并清掉角色资源关联。
create or replace function techbase.fn_resource_delete(p_id bigint)
returns void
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

  if not exists (
    select 1 from techbase.sys_resource r where r.id = p_id and r.tenant_id = v_tid
  ) then
    raise exception '资源不存在';
  end if;

  delete from techbase.sys_role_resource rr
   where rr.tenant_id = v_tid
     and (rr.resource_id = p_id
          or rr.resource_id in (
               select r.id from techbase.sys_resource r
               where r.tenant_id = v_tid and r.parent_id = p_id));

  delete from techbase.sys_resource r
   where r.tenant_id = v_tid and (r.id = p_id or r.parent_id = p_id);
end;
$$;

comment on function techbase.fn_resource_delete(bigint) is
  '删除资源：连同直接子级一起删，并清掉 sys_role_resource 关联';

-- ---------- 4. 授权：函数默认 PUBLIC EXECUTE，必须先收再放 ----------

revoke all on function techbase.fn_user_create(varchar, varchar, varchar, varchar, varchar, varchar, bigint, smallint, bigint[]) from public, anon;
revoke all on function techbase.fn_user_assign_roles(bigint, bigint[]) from public, anon;
revoke all on function techbase.fn_user_update(bigint, varchar, varchar, varchar, varchar, bigint, smallint, bigint[]) from public, anon;
revoke all on function techbase.fn_user_delete(bigint) from public, anon;
revoke all on function techbase.fn_user_reset_password(bigint, varchar) from public, anon;
revoke all on function techbase.fn_permission_create(varchar, varchar, varchar, varchar, varchar, varchar, smallint) from public, anon;
revoke all on function techbase.fn_permission_update(bigint, varchar, varchar, varchar, varchar, varchar, smallint) from public, anon;
revoke all on function techbase.fn_permission_delete(bigint) from public, anon;
revoke all on function techbase.fn_resource_create(varchar, varchar, varchar, bigint, varchar, varchar, varchar, varchar, varchar, integer, smallint) from public, anon;
revoke all on function techbase.fn_resource_update(bigint, bigint, varchar, varchar, varchar, varchar, varchar, varchar, varchar, integer, smallint) from public, anon;
revoke all on function techbase.fn_resource_delete(bigint) from public, anon;

grant execute on function techbase.fn_user_create(varchar, varchar, varchar, varchar, varchar, varchar, bigint, smallint, bigint[]) to authenticated;
grant execute on function techbase.fn_user_assign_roles(bigint, bigint[]) to authenticated;
grant execute on function techbase.fn_user_update(bigint, varchar, varchar, varchar, varchar, bigint, smallint, bigint[]) to authenticated;
grant execute on function techbase.fn_user_delete(bigint) to authenticated;
grant execute on function techbase.fn_user_reset_password(bigint, varchar) to authenticated;
grant execute on function techbase.fn_permission_create(varchar, varchar, varchar, varchar, varchar, varchar, smallint) to authenticated;
grant execute on function techbase.fn_permission_update(bigint, varchar, varchar, varchar, varchar, varchar, smallint) to authenticated;
grant execute on function techbase.fn_permission_delete(bigint) to authenticated;
grant execute on function techbase.fn_resource_create(varchar, varchar, varchar, bigint, varchar, varchar, varchar, varchar, varchar, integer, smallint) to authenticated;
grant execute on function techbase.fn_resource_update(bigint, bigint, varchar, varchar, varchar, varchar, varchar, varchar, varchar, integer, smallint) to authenticated;
grant execute on function techbase.fn_resource_delete(bigint) to authenticated;

-- ---------- 5. 定向收口：用户 / 权限 / 资源不再接受 authenticated 直接写 ----------
-- 只收已经函数化的表；sys_role / sys_role_permission / sys_role_resource 已在 003 收过，
-- 其余表（流程 / 客户 / AI 等）等对应服务迁完再收。

revoke insert, update, delete on techbase.sys_user       from authenticated, anon;
revoke insert, update, delete on techbase.sys_user_role  from authenticated, anon;
revoke insert, update, delete on techbase.sys_permission from authenticated, anon;
revoke insert, update, delete on techbase.sys_resource   from authenticated, anon;

notify pgrst, 'reload schema';
