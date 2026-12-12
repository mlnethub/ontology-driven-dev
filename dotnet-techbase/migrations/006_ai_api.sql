-- =====================================================================
-- 006 · AI 对话与审计的 PostgREST 数据访问
--
-- 业务路径改走 PostgREST 之后，AI 侧的四张表要跟着收口（约定见 migrations/003）：
--   ai_config / chat_sessions / chat_messages / audit_logs
--   · 写全部收口成 SECURITY DEFINER 函数，表级写权限逐表收回；
--   · 租户一律取 techbase.current_tenant_id()，不接受客户端传 tenant_id；
--   · 函数内显式按 tenant_id 过滤 —— 表 owner 是超级用户，RLS 对它不生效；
--   · 函数默认 PUBLIC EXECUTE，必须先 revoke 再显式 grant authenticated。
--
-- 只收这四张表：其余表等对应服务迁完再收（未迁移的 Npgsql 租户会话还在写）。
--
-- 可重复执行。
-- =====================================================================

-- ---------- 1. AI 配置：upsert（租户内一行） ----------

create or replace function techbase.fn_ai_config_upsert(
  p_base_url   text,
  p_api_key    text,
  p_model_id   text,
  p_max_tokens integer,
  p_enabled    boolean,
  p_updated_by bigint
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

  insert into techbase.ai_config (tenant_id, base_url, api_key, model_id, max_tokens, enabled, updated_by, updated_at)
  values (
    v_tid,
    coalesce(p_base_url, ''),
    coalesce(p_api_key, ''),
    coalesce(p_model_id, ''),
    coalesce(p_max_tokens, 81920),
    coalesce(p_enabled, false),
    p_updated_by,
    now()
  )
  on conflict (tenant_id) do update set
    base_url   = excluded.base_url,
    api_key    = excluded.api_key,
    model_id   = excluded.model_id,
    max_tokens = excluded.max_tokens,
    enabled    = excluded.enabled,
    updated_by = excluded.updated_by,
    updated_at = now()
  where ai_config.tenant_id = v_tid;
end;
$$;

comment on function techbase.fn_ai_config_upsert(text, text, text, integer, boolean, bigint) is
  '按租户 upsert AI 配置（租户内一行）；租户取 current_tenant_id()，不接受客户端传参';

-- ---------- 2. AI 会话：新建 ----------

create or replace function techbase.fn_ai_session_create(
  p_user_id bigint,
  p_title   varchar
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

  if not exists (select 1 from techbase.sys_user u where u.id = p_user_id and u.tenant_id = v_tid) then
    raise exception '用户不存在';
  end if;

  insert into techbase.chat_sessions (tenant_id, user_id, title)
  values (v_tid, p_user_id, coalesce(nullif(btrim(p_title), ''), '新会话'))
  returning id into v_id;

  return v_id;
end;
$$;

comment on function techbase.fn_ai_session_create(bigint, varchar) is
  '新建 AI 会话并返回会话 id；租户取 current_tenant_id()，用户必须在该租户内';

-- ---------- 3. AI 消息：追加 + 刷新会话 updated_at（同一函数，原子） ----------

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

  update techbase.chat_sessions
     set updated_at = now()
   where id = p_session_id and tenant_id = v_tid;

  return v_id;
end;
$$;

comment on function techbase.fn_ai_message_append(bigint, bigint, varchar, text, jsonb, jsonb) is
  '追加一条 AI 消息并刷新会话 updated_at（同一函数内原子）；会话归属与租户都在库里校验';

-- ---------- 4. 审计日志 ----------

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
  v_tid uuid := techbase.current_tenant_id();
begin
  if v_tid is null then
    raise exception '无法解析当前租户：多 Organization 未指定 X-Tenant，或缺少成员投影';
  end if;

  insert into techbase.audit_logs (tenant_id, user_id, username, action, detail)
  values (v_tid, p_user_id, p_username, p_action, p_detail);
end;
$$;

comment on function techbase.fn_audit_log(bigint, varchar, varchar, text) is
  '写一条审计日志；租户取 current_tenant_id()，不接受客户端传 tenant_id';

-- ---------- 5. 授权：函数默认 PUBLIC EXECUTE，必须先收再放 ----------

revoke all on function techbase.fn_ai_config_upsert(text, text, text, integer, boolean, bigint) from public, anon;
revoke all on function techbase.fn_ai_session_create(bigint, varchar) from public, anon;
revoke all on function techbase.fn_ai_message_append(bigint, bigint, varchar, text, jsonb, jsonb) from public, anon;
revoke all on function techbase.fn_audit_log(bigint, varchar, varchar, text) from public, anon;

grant execute on function techbase.fn_ai_config_upsert(text, text, text, integer, boolean, bigint) to authenticated;
grant execute on function techbase.fn_ai_session_create(bigint, varchar) to authenticated;
grant execute on function techbase.fn_ai_message_append(bigint, bigint, varchar, text, jsonb, jsonb) to authenticated;
grant execute on function techbase.fn_audit_log(bigint, varchar, varchar, text) to authenticated;

-- ---------- 6. 定向收口：这四张表不再接受 authenticated 直接写 ----------
-- 读仍然开放（RLS 按租户过滤），写只能走上面的函数。

revoke insert, update, delete on techbase.ai_config     from authenticated, anon;
revoke insert, update, delete on techbase.chat_sessions from authenticated, anon;
revoke insert, update, delete on techbase.chat_messages from authenticated, anon;
revoke insert, update, delete on techbase.audit_logs    from authenticated, anon;

notify pgrst, 'reload schema';
