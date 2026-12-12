-- =====================================================================
-- 006 · 客户申请域的 PostgREST 读侧（视图）与写侧（SQL 函数 + RPC）
--
-- 客户申请与流程实例强耦合：提交要同时建实例 + 任务 + 历史 + 回写申请状态，
-- 撤回要同时终止实例 + 取消任务 + 回写申请状态 —— PostgREST 没有跨调用事务，
-- 所以这两件事各自收成一个函数（一个业务动作 = 一个 RPC）。
--
-- 铁律（同 migrations/003 / 005）：
--   · 写函数 security definer + set search_path；租户一律取 current_tenant_id()，
--     不接受客户端传参；函数内显式按 tenant_id 过滤。
--   · 读视图用 security_invoker，让 RLS 继续兜底。
--   · 函数默认 PUBLIC EXECUTE，必须 revoke 后再显式 grant authenticated。
--   · 迁移末尾 notify pgrst, 'reload schema'。
--
-- 依赖：migrations/005_flow_api.sql（fn_flow_start / fn_flow_terminate /
--       fn_flow_project_status）—— 迁移按文件序号顺序执行。
--
-- 可重复执行。
-- =====================================================================

-- ---------- 1. 读侧视图 ----------
-- 客户申请列表：只暴露未删除（flag = 1）的行，列集与旧实现一致。
create or replace view techbase.v_customer_applications with (security_invoker = true) as
select id,
       customer_no,
       customer_name,
       customer_type,
       industry,
       contact_person,
       contact_phone,
       customer_level,
       address,
       remark,
       status,
       applicant_id,
       applicant_name,
       instance_id,
       created_by,
       created_at,
       updated_by,
       updated_at
from techbase.customer_application
where flag = 1;

comment on view techbase.v_customer_applications is
  '客户申请列表（只含未删除行）；security_invoker，RLS 按租户兜底';

-- 我的申请：客户申请 ⟕ 流程实例（带流程状态）
create or replace view techbase.v_customer_requests with (security_invoker = true) as
select c.id,
       c.customer_no,
       c.customer_name,
       c.customer_type,
       c.industry,
       c.contact_person,
       c.contact_phone,
       c.customer_level,
       c.address,
       c.remark,
       c.status,
       c.applicant_id,
       c.applicant_name,
       c.instance_id,
       c.created_at,
       c.updated_at,
       i.status as flow_status
from techbase.customer_application c
left join techbase.flow_instance i on i.id = c.instance_id
where c.flag = 1;

comment on view techbase.v_customer_requests is
  '我的申请（客户申请 ⟕ 流程实例）；security_invoker，RLS 按租户兜底';

-- ---------- 2. 写函数：草稿 ----------
create or replace function techbase.fn_customer_create_draft(
  p_customer_no    text,
  p_customer_name  text,
  p_customer_type  text,
  p_industry       text,
  p_contact_person text,
  p_contact_phone  text,
  p_customer_level text,
  p_address        text,
  p_remark         text,
  p_applicant_id   bigint,
  p_applicant_name text,
  p_user_id        bigint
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

  if exists (
    select 1 from techbase.customer_application c
    where c.tenant_id = v_tid and c.customer_no = p_customer_no
  ) then
    raise exception '客户编号已存在';
  end if;

  insert into techbase.customer_application
    (tenant_id, customer_no, customer_name, customer_type, industry, contact_person,
     contact_phone, customer_level, address, remark, status, applicant_id, applicant_name,
     created_by, updated_by)
  values
    (v_tid, p_customer_no, p_customer_name, p_customer_type, p_industry, p_contact_person,
     p_contact_phone, p_customer_level, p_address, p_remark, '草稿', p_applicant_id,
     p_applicant_name, p_user_id, p_user_id)
  returning id into v_id;

  return v_id;
end;
$$;

comment on function techbase.fn_customer_create_draft(text, text, text, text, text, text, text, text, text, bigint, text, bigint) is
  '新建客户申请草稿；客户编号租户内唯一';

create or replace function techbase.fn_customer_update_draft(
  p_id             bigint,
  p_customer_name  text,
  p_customer_type  text,
  p_industry       text,
  p_contact_person text,
  p_contact_phone  text,
  p_customer_level text,
  p_address        text,
  p_remark         text,
  p_user_id        bigint
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid    uuid := techbase.current_tenant_id();
  v_status text;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select c.status into v_status
  from techbase.customer_application c
  where c.id = p_id and c.tenant_id = v_tid;

  if v_status is null then
    raise exception '客户申请不存在';
  end if;

  if v_status not in ('草稿', '已驳回') then
    raise exception '当前状态「%」不允许修改', v_status;
  end if;

  update techbase.customer_application
     set customer_name  = p_customer_name,
         customer_type  = p_customer_type,
         industry       = p_industry,
         contact_person = p_contact_person,
         contact_phone  = p_contact_phone,
         customer_level = p_customer_level,
         address        = p_address,
         remark         = p_remark,
         status         = '草稿',
         updated_by     = p_user_id,
         updated_at     = now()
   where id = p_id and tenant_id = v_tid and flag = 1;
end;
$$;

comment on function techbase.fn_customer_update_draft(bigint, text, text, text, text, text, text, text, text, bigint) is
  '更新客户申请草稿（状态回到草稿）；只有「草稿 / 已驳回」可改';

-- ---------- 3. 写函数：提交 ----------
-- 一个函数内完成：建流程实例 + START 历史 + 首节点任务 + 回写申请状态。
create or replace function techbase.fn_customer_submit(
  p_application_id       bigint,
  p_def_code             text,
  p_business_object_refs jsonb,
  p_variables            jsonb,
  p_creator_id           bigint,
  p_applicant_id         bigint,
  p_applicant_name       text,
  p_ops                  jsonb
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid        uuid := techbase.current_tenant_id();
  v_app        techbase.customer_application%rowtype;
  v_def_id     bigint;
  v_instance_id bigint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select * into v_app
  from techbase.customer_application c
  where c.id = p_application_id and c.tenant_id = v_tid;

  if not found then
    raise exception '客户申请不存在';
  end if;

  if v_app.status not in ('草稿', '已驳回') then
    raise exception '当前状态「%」不允许提交', v_app.status;
  end if;

  select d.id into v_def_id
  from techbase.flow_definition d
  where d.code = p_def_code and d.tenant_id = v_tid and d.status = 1;

  if v_def_id is null then
    raise exception '客户申请审批流程未发布';
  end if;

  v_instance_id := techbase.fn_flow_start(
    v_def_id,
    v_app.customer_no,
    p_business_object_refs,
    p_variables,
    p_creator_id,
    p_ops);

  update techbase.customer_application
     set instance_id    = v_instance_id,
         status         = '待客户经理审批',
         applicant_id   = p_applicant_id,
         applicant_name = p_applicant_name,
         updated_by     = p_creator_id,
         updated_at     = now()
   where id = p_application_id and tenant_id = v_tid;

  return v_instance_id;
end;
$$;

comment on function techbase.fn_customer_submit(bigint, text, jsonb, jsonb, bigint, bigint, text, jsonb) is
  '提交客户申请：建流程实例 + 动作序列 + 回写申请状态（单函数原子）';

-- ---------- 4. 写函数：撤回 ----------
-- 一个函数内完成：校验「无人处理」→ 终止流程实例 → 回写申请状态。
create or replace function techbase.fn_customer_withdraw(
  p_application_id bigint,
  p_operator_id    bigint,
  p_operator_name  text
)
returns bigint
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid         uuid := techbase.current_tenant_id();
  v_app         techbase.customer_application%rowtype;
  v_instance_id bigint;
  v_handled     bigint;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  select * into v_app
  from techbase.customer_application c
  where c.id = p_application_id and c.tenant_id = v_tid;

  if not found then
    raise exception '客户申请不存在';
  end if;

  if v_app.status <> '待客户经理审批' then
    raise exception '只有待客户经理审批的申请可以撤回';
  end if;

  v_instance_id := coalesce(v_app.instance_id, 0);

  if v_instance_id > 0 then
    select count(*) into v_handled
    from techbase.flow_task t
    where t.instance_id = v_instance_id
      and t.tenant_id = v_tid
      and t.status in ('DONE', 'CANCEL')
      and t.action is not null;

    if v_handled > 0 then
      raise exception '审批人已处理，无法撤回';
    end if;

    perform techbase.fn_flow_terminate(v_instance_id, p_operator_id, p_operator_name, '申请人撤回');
  end if;

  update techbase.customer_application
     set status      = '草稿',
         instance_id = null,
         updated_by  = p_operator_id,
         updated_at  = now()
   where id = p_application_id and tenant_id = v_tid;

  return v_instance_id;
end;
$$;

comment on function techbase.fn_customer_withdraw(bigint, bigint, text) is
  '撤回客户申请：校验无人处理 + 终止流程 + 回写申请状态（单函数原子）；返回被终止的实例 id';

-- ---------- 5. 写函数：按实例同步业务状态 ----------
create or replace function techbase.fn_customer_sync_status(
  p_instance_id bigint,
  p_status_map  jsonb
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
begin
  perform techbase.fn_flow_project_status(p_instance_id, p_status_map);
end;
$$;

comment on function techbase.fn_customer_sync_status(bigint, jsonb) is
  '按流程实例状态同步客户申请状态；映射表由调用方给（角色码 / 实例状态 → 业务状态）';

-- ---------- 6. 授权：函数默认 PUBLIC EXECUTE，必须先收再放 ----------
revoke all on function techbase.fn_customer_create_draft(text, text, text, text, text, text, text, text, text, bigint, text, bigint) from public, anon;
revoke all on function techbase.fn_customer_update_draft(bigint, text, text, text, text, text, text, text, text, bigint) from public, anon;
revoke all on function techbase.fn_customer_submit(bigint, text, jsonb, jsonb, bigint, bigint, text, jsonb) from public, anon;
revoke all on function techbase.fn_customer_withdraw(bigint, bigint, text) from public, anon;
revoke all on function techbase.fn_customer_sync_status(bigint, jsonb) from public, anon;

grant execute on function techbase.fn_customer_create_draft(text, text, text, text, text, text, text, text, text, bigint, text, bigint) to authenticated;
grant execute on function techbase.fn_customer_update_draft(bigint, text, text, text, text, text, text, text, text, bigint) to authenticated;
grant execute on function techbase.fn_customer_submit(bigint, text, jsonb, jsonb, bigint, bigint, text, jsonb) to authenticated;
grant execute on function techbase.fn_customer_withdraw(bigint, bigint, text) to authenticated;
grant execute on function techbase.fn_customer_sync_status(bigint, jsonb) to authenticated;

grant select on techbase.v_customer_applications to authenticated;
grant select on techbase.v_customer_requests to authenticated;

-- ---------- 7. 定向收口：客户申请表不再接受 authenticated 直接写 ----------
revoke insert, update, delete on techbase.customer_application from authenticated, anon;

notify pgrst, 'reload schema';
