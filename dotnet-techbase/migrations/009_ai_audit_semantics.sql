-- =====================================================================
-- 009_ai_audit_semantics.sql —— AI 消息与审计的口径修正 / 加固
--
-- 两条都是「迁到 PostgREST 之后发现的口径问题」，不影响表结构：
--
--   1. fn_ai_message_append：只有**助手**消息才算「会话有更新」。
--      006 里对用户消息也刷新 chat_sessions.updated_at，与迁移前口径不一致
--      （用户刚发完问题，会话排序就被顶上去）。恢复原口径。
--
--   2. fn_audit_log：调用方传进来的 p_user_id / p_username **不再采信**，
--      审计身份一律由 token 解析（tenant_members.subject = sub → 同用户名的 sys_user）。
--      原来任何 authenticated 都能用任意 user_id / username 写审计行（租户内可伪造），
--      这是函数式写面的固有缺口，这里在函数里补上边界：
--        · 传了 p_user_id 但与当前身份不符 → 直接报错；
--        · p_username 保留在签名里（调用方还在传），但落库用库里的值。
--
-- 依赖：006_ai_api.sql、008_final_lockdown.sql。
-- 可重复执行，末尾 notify pgrst, 'reload schema'。
-- =====================================================================

-- ---------- 1. AI 消息：只有助手消息刷新会话 updated_at ----------
create or replace function techbase.fn_ai_message_append(
  p_session_id bigint,
  p_user_id    bigint,
  p_role       varchar,
  p_content    text,
  p_renders    jsonb,
  p_tool_calls jsonb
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

  -- 会话必须属于当前租户且属于该用户
  if not exists (
    select 1
    from techbase.chat_sessions s
    where s.id = p_session_id and s.tenant_id = v_tid and s.user_id = p_user_id
  ) then
    raise exception '会话不存在或无权访问。';
  end if;

  insert into techbase.chat_messages (tenant_id, session_id, role, content, renders, tool_calls)
  values (
    v_tid,
    p_session_id,
    coalesce(p_role, 'user'),
    coalesce(p_content, ''),
    coalesce(p_renders, '[]'::jsonb),
    coalesce(p_tool_calls, '[]'::jsonb)
  )
  returning id into v_id;

  -- 只有助手消息算「会话有更新」（与迁移前口径一致）
  if coalesce(p_role, 'user') = 'assistant' then
    update techbase.chat_sessions
       set updated_at = now()
     where id = p_session_id and tenant_id = v_tid;
  end if;

  return v_id;
end;
$$;

comment on function techbase.fn_ai_message_append(bigint, bigint, varchar, text, jsonb, jsonb) is
  '追加一条 AI 消息（会话归属与租户在库里校验）；只有助手消息刷新会话 updated_at';

-- ---------- 2. 审计：身份由 token 解析，调用方传的用户不采信 ----------
create or replace function techbase.fn_audit_log(
  p_user_id  bigint,
  p_username varchar,
  p_action   varchar,
  p_detail   text
)
returns void
language plpgsql
security definer
set search_path = techbase, public, pg_temp
as $$
declare
  v_tid  uuid := techbase.current_tenant_id();
  v_sub  text := auth.jwt() ->> 'sub';
  v_uid  bigint;
  v_name varchar;
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  if v_sub is null or btrim(v_sub) = '' then
    raise exception '无法解析当前身份：token 缺少 sub';
  end if;

  -- 调用方自己的本地用户：成员投影（tenant_members.subject = sub）→ 同用户名的 sys_user。
  -- 注意不能按 sys_user.subject 匹配：Keycloak 用户的 sub 与本地档案的 subject 可能不同源，
  -- 成员投影才是「这个 token 属于哪个本地账号」的权威。
  select u.id, u.username
    into v_uid, v_name
  from techbase.sys_user u
  join techbase.tenant_members tm
    on tm.tenant_id = u.tenant_id
   and tm.username  = u.username
  where u.tenant_id = v_tid
    and tm.subject  = v_sub
  order by u.id
  limit 1;

  if v_uid is null then
    -- 只有成员投影、还没有 sys_user 档案：仍按成员名记名，用户 id 留空
    select tm.username
      into v_name
    from techbase.tenant_members tm
    where tm.tenant_id = v_tid
      and tm.subject  = v_sub
    order by tm.username
    limit 1;
  end if;

  if p_user_id is not null and (v_uid is null or p_user_id <> v_uid) then
    raise exception '审计用户与当前身份不符';
  end if;

  insert into techbase.audit_logs (tenant_id, user_id, username, action, detail)
  values (v_tid, v_uid, v_name, p_action, p_detail);
end;
$$;

comment on function techbase.fn_audit_log(bigint, varchar, varchar, text) is
  '写一条审计日志；租户取 current_tenant_id()，审计身份由 token 解析（成员投影 → sys_user），'
  '调用方传的 p_user_id 只做一致性校验、p_username 不采信';

-- ---------- 3. 授权（create or replace 保留原 ACL，这里显式再收一遍） ----------
revoke all on function techbase.fn_ai_message_append(bigint, bigint, varchar, text, jsonb, jsonb) from public, anon;
revoke all on function techbase.fn_audit_log(bigint, varchar, varchar, text) from public, anon;

grant execute on function techbase.fn_ai_message_append(bigint, bigint, varchar, text, jsonb, jsonb) to authenticated;
grant execute on function techbase.fn_audit_log(bigint, varchar, varchar, text) to authenticated;

notify pgrst, 'reload schema';
