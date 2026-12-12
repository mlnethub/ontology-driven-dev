-- 初始化数据库级设置 app.settings.jwt_exp（Supabase 部分内置函数会读它）。
-- 与官方 docker/volumes/db/jwt.sql 一致；只在首次初始化时执行。

\set jwt_exp `echo "$JWT_EXP"`

ALTER DATABASE postgres SET "app.settings.jwt_exp" TO :'jwt_exp';
