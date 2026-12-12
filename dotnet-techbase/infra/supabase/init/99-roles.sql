-- 把 Supabase 内部角色的口令对齐到 POSTGRES_PASSWORD。
--
-- 镜像自带这些角色（anon / authenticated / service_role / authenticator /
-- supabase_*_admin / pgbouncer），但口令不是我们的 POSTGRES_PASSWORD。
-- PostgREST 以 `authenticator` 连接并 SET ROLE 到 token 里的角色，
-- 口令不对就是启动后一直连不上库。
--
-- 只在数据卷为空（首次初始化）时执行；改口令需要重建卷或手工 ALTER ROLE。
--
-- 内容与 supabase/supabase 官方 docker/volumes/db/roles.sql 一致（开发环境用，
-- 生产请改用 secret 管理而不是把口令写进环境变量）。

\set pgpass `echo "$POSTGRES_PASSWORD"`

ALTER USER authenticator WITH PASSWORD :'pgpass';
ALTER USER pgbouncer WITH PASSWORD :'pgpass';
ALTER USER supabase_auth_admin WITH PASSWORD :'pgpass';
ALTER USER supabase_functions_admin WITH PASSWORD :'pgpass';
ALTER USER supabase_storage_admin WITH PASSWORD :'pgpass';
