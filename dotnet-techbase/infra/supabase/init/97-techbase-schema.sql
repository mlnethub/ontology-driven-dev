-- 建独立 schema `techbase` 并授权（只在数据卷为空、首次初始化时执行）。
--
-- 为什么放在这里而不是只靠 migrations/000：
--   PostgREST 启动时就要按 db-schemas=techbase 加载 schema cache，schema 不存在会
--   一直 unhealthy（日志里是 `schema "techbase" does not exist`），把「起栈」和
--   「跑迁移」绑成了先后依赖。先建空 schema，栈可以全绿，迁移再往里放对象；
--   之后 DDL 会由镜像自带的事件触发器 NOTIFY pgrst 触发 schema cache 重载。
--
-- migrations/000_supabase_compat.sql 里的 create schema if not exists techbase 与
-- 这里的授权是幂等的，两边都留着：纯 PostgreSQL（无本初始化脚本）也能跑。

create schema if not exists techbase;

comment on schema techbase is
  'dotnet-techbase 业务对象；与 Supabase 自带的 public / auth / storage 隔离，PostgREST 只暴露这个 schema';

grant usage on schema techbase to anon, authenticated, service_role;

do $$
begin
  if exists (select 1 from pg_roles where rolname = 'authenticator') then
    execute 'grant usage on schema techbase to authenticator';
  end if;
end $$;
