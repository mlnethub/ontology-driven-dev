-- =====================================================================
-- 005 · 流程域的 PostgREST 读侧（视图 / 读函数）与写侧（SQL 函数 + RPC）
--
-- 迁移到 Supabase .NET SDK 之后：
--   · 读：PostgREST 表达不了的 JOIN 收成 security_invoker 视图，RLS 继续兜底；
--     3 表 JOIN 的「角色 → 分配人」收成读函数。
--   · 写：全部收口成 SQL 函数。引擎在 C# 侧算图（图遍历 / 网关分支 / 表达式求值 /
--     role→assignee 解析），把「要落库的动作」算成一个 jsonb 动作序列传给函数；
--     函数内部按顺序完成全部 INSERT/UPDATE，一次提交。
--     PostgREST 没有跨调用事务，所以「一个业务动作 = 一个 RPC」，动作内部必须原子。
--
-- 动作序列（p_ops）的 op 约定：
--   {"op":"task",    ...flow_task 列...}             新建待办任务
--   {"op":"history", ...flow_history 列...}          追加一条历史
--   {"op":"end",     "instance_status":"APPROVED"}    到达结束节点：取消剩余 TODO 并结束实例
--
-- 铁律（同 migrations/003）：
--   · 写函数 security definer + set search_path；租户一律取 current_tenant_id()，
--     不接受客户端传参；函数内显式按 tenant_id 过滤 —— 表 owner 是超级用户，
--     RLS 对它不生效，不显式过滤就是跨租户写。
--   · 读函数 / 视图用 invoker（视图写 with (security_invoker = true)），让 RLS 继续兜底。
--   · 函数默认 PUBLIC EXECUTE，必须 revoke 后再显式 grant authenticated。
--   · 迁移末尾 notify pgrst, 'reload schema'。
--
-- 可重复执行。
-- =====================================================================

-- ---------- 1. 读函数：角色 → 分配人 ----------
-- 3 表 JOIN（sys_user ⋈ sys_user_role ⋈ sys_role）+ order by u.id limit 1，
-- PostgREST 表达不了，故收成函数。invoker：RLS 继续按租户兜底。
create or replace function techbase.fn_flow_assignee(p_role_ref text)
returns table (
  id   bigint,
  name text
)
language sql
stable
security invoker
set search_path = techbase, public, pg_temp
as $$
  select a.id, a.name
  from (
    select u.id as id, coalesce(u.real_name, u.username) as name
    from techbase.sys_user u
    join techbase.sys_user_role ur on ur.user_id = u.id
    join techbase.sys_role r on r.id = ur.role_id
    where r.code = p_role_ref
      and u.status = 1
    order by u.id
    limit 1
  ) a;
$$;

comment on function techbase.fn_flow_assignee(text) is
  '按角色编码解析第一个可用分配人（id / name）；invoker，RLS 按租户兜底';

-- ---------- 2. 读侧视图 ----------
-- 视图一律 security_invoker：查询以调用者身份执行，RLS 继续生效。

-- 实例列表：flow_instance ⋈ flow_definition
create or replace view techbase.v_flow_instances with (security_invoker = true) as
select i.id,
       i.def_id,
       i.business_key,
       i.creator_id,
       i.status,
       i.started_at,
       i.ended_at,
       d.name as def_name,
       d.code as def_code
from techbase.flow_instance i
join techbase.flow_definition d on d.id = i.def_id;

comment on view techbase.v_flow_instances is
  '流程实例列表（实例 ⋈ 定义）；security_invoker，RLS 按租户兜底';

-- 任务列表：flow_task ⋈ flow_instance
create or replace view techbase.v_flow_tasks with (security_invoker = true) as
select t.id,
       t.tenant_id,
       t.instance_id,
       t.activity_id,
       t.activity_type,
       t.activity_name,
       t.role_ref,
       t.behavior_ref,
       t.sub_flow_ref,
       t.assignee_id,
       t.assignee_name,
       t.status,
       t.action,
       t.comment,
       t.created_at,
       t.claimed_at,
       t.done_at,
       t.deadline,
       i.business_key
from techbase.flow_task t
join techbase.flow_instance i on i.id = t.instance_id;

comment on view techbase.v_flow_tasks is
  '流程任务列表（任务 ⋈ 实例）；security_invoker，RLS 按租户兜底';

-- 工作台待办：flow_task ⋈ flow_instance ⟕ customer_application（只看未删除的申请）
create or replace view techbase.v_workbench_todo with (security_invoker = true) as
select t.id,
       t.instance_id,
       t.activity_id,
       t.activity_type,
       t.activity_name,
       t.role_ref,
       t.assignee_id,
       t.assignee_name,
       t.status,
       t.action,
       t.comment,
       t.created_at,
       i.business_key,
       i.started_at,
       c.customer_name,
       c.customer_no,
       c.applicant_name
from techbase.flow_task t
join techbase.flow_instance i on i.id = t.instance_id
left join techbase.customer_application c on c.instance_id = i.id and c.flag = 1;

comment on view techbase.v_workbench_todo is
  '工作台待办（任务 ⋈ 实例 ⟕ 客户申请）；security_invoker，RLS 按租户兜底';

-- 工作台已办：同上，只是列集不同（多 done_at，少 started_at / applicant_name）
create or replace view techbase.v_workbench_done with (security_invoker = true) as
select t.id,
       t.instance_id,
       t.activity_id,
       t.activity_type,
       t.activity_name,
       t.role_ref,
       t.assignee_id,
       t.assignee_name,
       t.status,
       t.action,
       t.comment,
       t.created_at,
       t.done_at,
       i.business_key,
       c.customer_name,
       c.customer_no
from techbase.flow_task t
join techbase.flow_instance i on i.id = t.instance_id
left join techbase.customer_application c on c.instance_id = i.id and c.flag = 1;

comment on view techbase.v_workbench_done is
  '工作台已办（任务 ⋈ 实例 ⟕ 客户申请）；security_invoker，RLS 按租户兜底';

-- ---------- 3. 写函数：内部助手 ----------
-- 动作序列落地。租户仍然只认 current_tenant_id()，不接受客户端传参。
create or replace function techbase.fn_flow_apply_ops(
  p_instance_id bigint,
  p_ops         jsonb
)
returns jsonb
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid    uuid := techbase.current_tenant_id();
  v_op     record;
  v_status text := null;
  v_ended  boolean := false;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  for v_op in
    select * from jsonb_to_recordset(coalesce(p_ops, '[]'::jsonb)) as x(
      op             text,
      activity_id    text,
      activity_type  text,
      activity_name  text,
      role_ref       text,
      behavior_ref   text,
      assignee_id    bigint,
      assignee_name  text,
      task_status    text,
      operator_id    bigint,
      operator_name  text,
      action         text,
      comment        text,
      from_activity  text,
      to_activity    text,
      instance_status text)
  loop
    if v_op.op = 'task' then
      insert into techbase.flow_task
        (tenant_id, instance_id, activity_id, activity_type, activity_name, role_ref,
         behavior_ref, assignee_id, assignee_name, status)
      values
        (v_tid, p_instance_id, v_op.activity_id, v_op.activity_type, v_op.activity_name,
         v_op.role_ref, v_op.behavior_ref, v_op.assignee_id, v_op.assignee_name,
         coalesce(v_op.task_status, 'TODO'));
    elsif v_op.op = 'history' then
      insert into techbase.flow_history
        (tenant_id, instance_id, activity_id, activity_name, operator_id, operator_name,
         action, comment, from_activity, to_activity)
      values
        (v_tid, p_instance_id, v_op.activity_id, v_op.activity_name, v_op.operator_id,
         v_op.operator_name, v_op.action, v_op.comment, v_op.from_activity, v_op.to_activity);
    elsif v_op.op = 'end' then
      -- 到达结束节点：取消实例下剩余的待办任务，并给实例盖上结束状态
      update techbase.flow_task
         set status = 'CANCEL', done_at = now()
       where instance_id = p_instance_id and tenant_id = v_tid and status = 'TODO';
      v_status := coalesce(v_op.instance_status, 'APPROVED');
      v_ended  := true;
    end if;
  end loop;

  return jsonb_build_object('status', v_status, 'ended', v_ended);
end;
$$;

comment on function techbase.fn_flow_apply_ops(bigint, jsonb) is
  '按顺序执行 C# 算好的动作序列（新建任务 / 追加历史 / 到达结束）；返回实例目标状态与是否结束';

-- 流程实例状态 → 客户申请状态 的投影。
-- 「角色码 / 实例状态 → 业务状态」的映射表由 C# 传入，库里不做业务判断。
create or replace function techbase.fn_flow_project_status(
  p_instance_id bigint,
  p_status_map  jsonb
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid            uuid := techbase.current_tenant_id();
  v_instance_state text;
  v_role_ref       text;
  v_status         text;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if p_status_map is null then
    return;
  end if;

  select i.status into v_instance_state
  from techbase.flow_instance i
  where i.id = p_instance_id and i.tenant_id = v_tid;

  if v_instance_state is null then
    return;
  end if;

  if v_instance_state = 'RUNNING' then
    select t.role_ref into v_role_ref
    from techbase.flow_task t
    where t.instance_id = p_instance_id and t.tenant_id = v_tid and t.status = 'TODO'
    order by t.id
    limit 1;

    if v_role_ref is null then
      return;
    end if;

    v_status := p_status_map ->> v_role_ref;
  else
    v_status := p_status_map ->> v_instance_state;
  end if;

  if v_status is null then
    return;
  end if;

  update techbase.customer_application
     set status = v_status, updated_at = now()
   where instance_id = p_instance_id and tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_flow_project_status(bigint, jsonb) is
  '把流程实例状态投影成客户申请状态；映射表由调用方给（角色码 / 实例状态 → 业务状态）';

-- ---------- 4. 写函数：流程定义 ----------
create or replace function techbase.fn_flow_definition_create(
  p_code             text,
  p_name             text,
  p_flow_type        text,
  p_trigger_type     text,
  p_trigger_behavior text,
  p_description      text,
  p_node_graph       jsonb,
  p_user_id          bigint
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

  if coalesce(btrim(p_code), '') = '' or coalesce(btrim(p_name), '') = '' then
    raise exception '流程编码与名称为必填项';
  end if;

  if exists (
    select 1 from techbase.flow_definition d
    where d.tenant_id = v_tid and d.code = btrim(p_code)
  ) then
    raise exception '流程编码已存在';
  end if;

  insert into techbase.flow_definition
    (tenant_id, code, name, flow_type, trigger_type, trigger_behavior, description,
     node_graph, version, status, created_by)
  values
    (v_tid, btrim(p_code), btrim(p_name), coalesce(p_flow_type, 'APPROVAL'),
     coalesce(p_trigger_type, 'MANUAL'), p_trigger_behavior, p_description,
     coalesce(p_node_graph, '{"nodes":[],"edges":[]}'::jsonb), 1, 0, p_user_id)
  returning id into v_id;

  return v_id;
end;
$$;

comment on function techbase.fn_flow_definition_create(text, text, text, text, text, text, jsonb, bigint) is
  '新建流程定义（草稿状态 status=0）；编码租户内唯一';

create or replace function techbase.fn_flow_definition_update(
  p_id               bigint,
  p_name             text,
  p_flow_type        text,
  p_trigger_type     text,
  p_trigger_behavior text,
  p_description      text,
  p_node_graph       jsonb
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid    uuid := techbase.current_tenant_id();
  v_status smallint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select d.status into v_status
  from techbase.flow_definition d
  where d.id = p_id and d.tenant_id = v_tid;

  if v_status is null then
    raise exception '流程定义不存在';
  end if;

  if v_status = 1 then
    raise exception '已发布流程不可直接编辑';
  end if;

  -- null 表示不更新（与原 coalesce 语义一致）
  update techbase.flow_definition
     set name             = coalesce(p_name, name),
         flow_type        = coalesce(p_flow_type, flow_type),
         trigger_type     = coalesce(p_trigger_type, trigger_type),
         trigger_behavior = coalesce(p_trigger_behavior, trigger_behavior),
         description      = coalesce(p_description, description),
         node_graph       = coalesce(p_node_graph, node_graph),
         updated_at       = now()
   where id = p_id and tenant_id = v_tid;

  return p_id;
end;
$$;

comment on function techbase.fn_flow_definition_update(bigint, text, text, text, text, text, jsonb) is
  '更新流程定义（null 字段不动）；已发布（status=1）的定义不可直接编辑';

create or replace function techbase.fn_flow_definition_publish(p_id bigint)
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
    select 1 from techbase.flow_definition d where d.id = p_id and d.tenant_id = v_tid
  ) then
    raise exception '流程定义不存在';
  end if;

  update techbase.flow_definition
     set status = 1, updated_at = now()
   where id = p_id and tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_flow_definition_publish(bigint) is
  '发布流程定义（status=1）；图结构校验在 C# 侧做';

-- ---------- 5. 写函数：流程动作 ----------
-- start：flow_instance INSERT → flow_history INSERT(START) → 动作序列 → flow_instance UPDATE
create or replace function techbase.fn_flow_start(
  p_def_id                bigint,
  p_business_key          text,
  p_business_object_refs  jsonb,
  p_variables             jsonb,
  p_creator_id            bigint,
  p_ops                   jsonb
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid uuid := techbase.current_tenant_id();
  v_id  bigint;
  v_res jsonb;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if not exists (
    select 1 from techbase.flow_definition d where d.id = p_def_id and d.tenant_id = v_tid
  ) then
    raise exception '流程定义不存在';
  end if;

  insert into techbase.flow_instance
    (tenant_id, def_id, business_key, business_object_refs, current_activity_ids,
     variables, creator_id, status)
  values
    (v_tid, p_def_id, p_business_key, coalesce(p_business_object_refs, '[]'::jsonb),
     '[]'::jsonb, coalesce(p_variables, '{}'::jsonb), p_creator_id, 'RUNNING')
  returning id into v_id;

  insert into techbase.flow_history
    (tenant_id, instance_id, activity_id, activity_name, operator_id, operator_name,
     action, comment, from_activity, to_activity)
  values
    (v_tid, v_id, null, '开始', p_creator_id, null, 'START', null, null, null);

  v_res := techbase.fn_flow_apply_ops(v_id, p_ops);

  update techbase.flow_instance
     set status = coalesce(v_res ->> 'status', 'RUNNING'),
         ended_at = case
                      when coalesce((v_res ->> 'ended')::boolean, false) then now()
                      else ended_at
                    end,
         current_activity_ids = coalesce(
           (select jsonb_agg(t.activity_id order by t.id)
              from techbase.flow_task t
             where t.instance_id = v_id and t.tenant_id = v_tid and t.status = 'TODO'),
           '[]'::jsonb),
         updated_at = now()
   where id = v_id and tenant_id = v_tid;

  return v_id;
end;
$$;

comment on function techbase.fn_flow_start(bigint, text, jsonb, jsonb, bigint, jsonb) is
  '启动流程实例：建实例 + START 历史 + 动作序列 + 回写 current_activity_ids';

-- approve / reject：flow_task → DONE → 历史 → 推进（动作序列）→ flow_instance UPDATE
create or replace function techbase.fn_flow_complete(
  p_task_id             bigint,
  p_action              text,
  p_comment             text,
  p_operator_id         bigint,
  p_operator_name       text,
  p_ops                 jsonb,
  p_customer_status_map jsonb
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid      uuid := techbase.current_tenant_id();
  v_task     techbase.flow_task%rowtype;
  v_instance techbase.flow_instance%rowtype;
  v_res      jsonb;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select * into v_task
  from techbase.flow_task t
  where t.id = p_task_id and t.tenant_id = v_tid;

  if not found then
    raise exception '任务不存在';
  end if;

  if v_task.status <> 'TODO' then
    raise exception '任务已处理，不能重复操作';
  end if;

  select * into v_instance
  from techbase.flow_instance i
  where i.id = v_task.instance_id and i.tenant_id = v_tid;

  if not found or v_instance.status <> 'RUNNING' then
    raise exception '流程实例已结束';
  end if;

  update techbase.flow_task
     set status = 'DONE', action = p_action, comment = p_comment, done_at = now()
   where id = p_task_id and tenant_id = v_tid and status = 'TODO';

  insert into techbase.flow_history
    (tenant_id, instance_id, activity_id, activity_name, operator_id, operator_name,
     action, comment, from_activity, to_activity)
  values
    (v_tid, v_instance.id, v_task.activity_id, v_task.activity_name, p_operator_id,
     p_operator_name, p_action, p_comment, null, null);

  v_res := techbase.fn_flow_apply_ops(v_instance.id, p_ops);

  update techbase.flow_instance
     set status = coalesce(v_res ->> 'status', status),
         ended_at = case
                      when coalesce((v_res ->> 'ended')::boolean, false) then now()
                      else ended_at
                    end,
         current_activity_ids = coalesce(
           (select jsonb_agg(t.activity_id order by t.id)
              from techbase.flow_task t
             where t.instance_id = v_instance.id and t.tenant_id = v_tid and t.status = 'TODO'),
           '[]'::jsonb),
         updated_at = now()
   where id = v_instance.id and tenant_id = v_tid;

  -- 业务状态同步与流程推进同一次提交（映射表由 C# 给）
  if p_customer_status_map is not null then
    perform techbase.fn_flow_project_status(v_instance.id, p_customer_status_map);
  end if;
end;
$$;

comment on function techbase.fn_flow_complete(bigint, text, text, bigint, text, jsonb, jsonb) is
  '审批通过 / 驳回：完成当前任务 + 历史 + 推进（动作序列）+ 回写实例状态与 current_activity_ids';

-- return（退回）：flow_task → CANCEL(RETURN) → 其余 TODO → CANCEL → 历史 → 动作序列 → 实例
create or replace function techbase.fn_flow_return(
  p_task_id             bigint,
  p_target_activity_id  text,
  p_comment             text,
  p_operator_id         bigint,
  p_operator_name       text,
  p_ops                 jsonb,
  p_customer_status_map jsonb
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid      uuid := techbase.current_tenant_id();
  v_task     techbase.flow_task%rowtype;
  v_instance techbase.flow_instance%rowtype;
  v_res      jsonb;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select * into v_task
  from techbase.flow_task t
  where t.id = p_task_id and t.tenant_id = v_tid;

  if not found then
    raise exception '任务不存在或已处理';
  end if;

  if v_task.status <> 'TODO' then
    raise exception '任务不存在或已处理';
  end if;

  select * into v_instance
  from techbase.flow_instance i
  where i.id = v_task.instance_id and i.tenant_id = v_tid;

  if not found then
    raise exception '流程实例不存在';
  end if;

  update techbase.flow_task
     set status = 'CANCEL', action = 'RETURN', comment = p_comment, done_at = now()
   where id = p_task_id and tenant_id = v_tid and status = 'TODO';

  -- 其余待办一并取消（与旧实现一致：不写 done_at）
  update techbase.flow_task
     set status = 'CANCEL'
   where instance_id = v_instance.id and tenant_id = v_tid and status = 'TODO';

  insert into techbase.flow_history
    (tenant_id, instance_id, activity_id, activity_name, operator_id, operator_name,
     action, comment, from_activity, to_activity)
  values
    (v_tid, v_instance.id, v_task.activity_id, v_task.activity_name, p_operator_id,
     p_operator_name, 'RETURN', p_comment, v_task.activity_id, p_target_activity_id);

  v_res := techbase.fn_flow_apply_ops(v_instance.id, p_ops);

  update techbase.flow_instance
     set status = 'RUNNING',
         ended_at = case
                      when coalesce((v_res ->> 'ended')::boolean, false) then now()
                      else ended_at
                    end,
         current_activity_ids = coalesce(
           (select jsonb_agg(t.activity_id order by t.id)
              from techbase.flow_task t
             where t.instance_id = v_instance.id and t.tenant_id = v_tid and t.status = 'TODO'),
           '[]'::jsonb),
         updated_at = now()
   where id = v_instance.id and tenant_id = v_tid;

  if p_customer_status_map is not null then
    perform techbase.fn_flow_project_status(v_instance.id, p_customer_status_map);
  end if;
end;
$$;

comment on function techbase.fn_flow_return(bigint, text, text, bigint, text, jsonb, jsonb) is
  '退回：取消当前任务与其余待办 + RETURN 历史 + 动作序列 + 实例回到 RUNNING';

-- terminate：flow_instance → TERMINATED → flow_task → CANCEL → 历史
create or replace function techbase.fn_flow_terminate(
  p_instance_id   bigint,
  p_operator_id   bigint,
  p_operator_name text,
  p_comment       text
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
    select 1 from techbase.flow_instance i where i.id = p_instance_id and i.tenant_id = v_tid
  ) then
    raise exception '流程实例不存在';
  end if;

  update techbase.flow_instance
     set status = 'TERMINATED', ended_at = now(), updated_at = now()
   where id = p_instance_id and tenant_id = v_tid;

  update techbase.flow_task
     set status = 'CANCEL', done_at = now()
   where instance_id = p_instance_id and tenant_id = v_tid and status = 'TODO';

  insert into techbase.flow_history
    (tenant_id, instance_id, activity_id, activity_name, operator_id, operator_name,
     action, comment, from_activity, to_activity)
  values
    (v_tid, p_instance_id, null, null, p_operator_id, p_operator_name, 'TERMINATE', p_comment, null, null);
end;
$$;

comment on function techbase.fn_flow_terminate(bigint, bigint, text, text) is
  '终止流程实例：实例置 TERMINATED、待办全部取消、追加 TERMINATE 历史';

-- transfer：单条 flow_task 换处理人
create or replace function techbase.fn_flow_transfer(
  p_task_id       bigint,
  p_assignee_id   bigint,
  p_assignee_name text
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid  uuid := techbase.current_tenant_id();
  v_status text;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select t.status into v_status
  from techbase.flow_task t
  where t.id = p_task_id and t.tenant_id = v_tid;

  if v_status is null then
    raise exception '任务不存在';
  end if;

  if v_status <> 'TODO' then
    raise exception '任务已处理，不能转办';
  end if;

  update techbase.flow_task
     set assignee_id = p_assignee_id, assignee_name = p_assignee_name
   where id = p_task_id and tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_flow_transfer(bigint, bigint, text) is
  '转办：把一条待办任务的处理人换成目标用户';

-- urge：单条 flow_history
create or replace function techbase.fn_flow_urge(
  p_task_id       bigint,
  p_operator_id   bigint,
  p_operator_name text
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid    uuid := techbase.current_tenant_id();
  v_task   techbase.flow_task%rowtype;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select * into v_task
  from techbase.flow_task t
  where t.id = p_task_id and t.tenant_id = v_tid;

  if not found then
    raise exception '任务不存在';
  end if;

  if v_task.status <> 'TODO' then
    raise exception '任务已处理，不能催办';
  end if;

  insert into techbase.flow_history
    (tenant_id, instance_id, activity_id, activity_name, operator_id, operator_name,
     action, comment, from_activity, to_activity)
  values
    (v_tid, v_task.instance_id, v_task.activity_id, v_task.activity_name, p_operator_id,
     p_operator_name, 'URGE', '催办', null, null);
end;
$$;

comment on function techbase.fn_flow_urge(bigint, bigint, text) is
  '催办：追加一条 URGE 历史';

-- ---------- 6. 授权：函数默认 PUBLIC EXECUTE，必须先收再放 ----------
revoke all on function techbase.fn_flow_assignee(text) from public, anon;
revoke all on function techbase.fn_flow_apply_ops(bigint, jsonb) from public, anon;
revoke all on function techbase.fn_flow_project_status(bigint, jsonb) from public, anon;
revoke all on function techbase.fn_flow_definition_create(text, text, text, text, text, text, jsonb, bigint) from public, anon;
revoke all on function techbase.fn_flow_definition_update(bigint, text, text, text, text, text, jsonb) from public, anon;
revoke all on function techbase.fn_flow_definition_publish(bigint) from public, anon;
revoke all on function techbase.fn_flow_start(bigint, text, jsonb, jsonb, bigint, jsonb) from public, anon;
revoke all on function techbase.fn_flow_complete(bigint, text, text, bigint, text, jsonb, jsonb) from public, anon;
revoke all on function techbase.fn_flow_return(bigint, text, text, bigint, text, jsonb, jsonb) from public, anon;
revoke all on function techbase.fn_flow_terminate(bigint, bigint, text, text) from public, anon;
revoke all on function techbase.fn_flow_transfer(bigint, bigint, text) from public, anon;
revoke all on function techbase.fn_flow_urge(bigint, bigint, text) from public, anon;

grant execute on function techbase.fn_flow_assignee(text) to authenticated;
grant execute on function techbase.fn_flow_apply_ops(bigint, jsonb) to authenticated;
grant execute on function techbase.fn_flow_project_status(bigint, jsonb) to authenticated;
grant execute on function techbase.fn_flow_definition_create(text, text, text, text, text, text, jsonb, bigint) to authenticated;
grant execute on function techbase.fn_flow_definition_update(bigint, text, text, text, text, text, jsonb) to authenticated;
grant execute on function techbase.fn_flow_definition_publish(bigint) to authenticated;
grant execute on function techbase.fn_flow_start(bigint, text, jsonb, jsonb, bigint, jsonb) to authenticated;
grant execute on function techbase.fn_flow_complete(bigint, text, text, bigint, text, jsonb, jsonb) to authenticated;
grant execute on function techbase.fn_flow_return(bigint, text, text, bigint, text, jsonb, jsonb) to authenticated;
grant execute on function techbase.fn_flow_terminate(bigint, bigint, text, text) to authenticated;
grant execute on function techbase.fn_flow_transfer(bigint, bigint, text) to authenticated;
grant execute on function techbase.fn_flow_urge(bigint, bigint, text) to authenticated;

grant select on techbase.v_flow_instances to authenticated;
grant select on techbase.v_flow_tasks to authenticated;
grant select on techbase.v_workbench_todo to authenticated;
grant select on techbase.v_workbench_done to authenticated;

-- ---------- 7. 定向收口：流程四张表不再接受 authenticated 直接写 ----------
-- 只收已经函数化的表；其余表等对应服务迁完再收（否则未迁移的 Npgsql 租户会话会写不进去）。
revoke insert, update, delete on techbase.flow_definition from authenticated, anon;
revoke insert, update, delete on techbase.flow_instance  from authenticated, anon;
revoke insert, update, delete on techbase.flow_task      from authenticated, anon;
revoke insert, update, delete on techbase.flow_history   from authenticated, anon;

notify pgrst, 'reload schema';
