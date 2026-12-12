#!/usr/bin/env bash
# scripts/start-stack.sh —— 一键起底座栈。
#
#   ./scripts/start-stack.sh
#
# 顺序是硬依赖，不能并行：
#   1. Keycloak 必须先健康 —— 否则取不到 JWKS
#   2. sync-jwks.sh 必须先把合并 JWKS 写进 .env —— PostgREST 启动时才读得到
#   3. db 必须 healthy 之后 rest / meta 才连得上（首次初始化要跑几十个 init-script）
#
# 重复执行是安全的：已经起来的容器不会重建；但如果你**轮换过 Keycloak 密钥**，
# 必须显式重建 PostgREST（验签密钥是启动时快照）：
#   ./scripts/sync-jwks.sh && docker compose up -d --force-recreate rest
set -euo pipefail

cd "$(dirname "$0")/.."
# shellcheck source=scripts/lib-stack.sh
. "$(dirname "$0")/lib-stack.sh"

step() { printf '\n\033[1m==> %s\033[0m\n' "$1"; }
die()  { printf '\033[31m%s\033[0m\n' "$1" >&2; exit 1; }

[ -f .env ] || die "找不到 .env，先跑 ./scripts/init-env.sh"
[ -f docker-compose.yml ] || die "找不到 docker-compose.yml"

step "1/5 校验 .env"
DUP=$(grep -oE '^[A-Za-z_][A-Za-z0-9_]*=' .env | sort | uniq -d || true)
[ -z "$DUP" ] || die "存在重复键（后者覆盖前者，可能让密钥变空）：$(echo $DUP | tr '\n' ' ')"
for key in POSTGRES_PASSWORD JWT_SECRET PG_META_CRYPTO_KEY KEYCLOAK_ADMIN_PASSWORD KEYCLOAK_DB_PASSWORD KEYCLOAK_HOST; do
  val=$(stack_env_get "$key")
  [ -n "$val" ] || die "$key 为空 —— 重跑 ./scripts/init-env.sh --force"
done
echo "  .env 关键项非空 ✓"

step "2/5 启动 Keycloak"
docker compose up -d keycloak-db keycloak
KC_MGMT=$(stack_env_get KEYCLOAK_MGMT_PORT); KC_MGMT="${KC_MGMT:-9000}"
stack_wait_http "http://127.0.0.1:${KC_MGMT}/health/ready" "Keycloak" 240 \
  || die "Keycloak 未能在 240 秒内就绪，查看: docker logs techbase-keycloak --tail 80"

step "3/5 合并 JWKS 到 .env"
./scripts/sync-jwks.sh
# compose 层用的是 ${KEYCLOAK_JWKS:-}（空默认值），因为 :? 会在解析阶段就报错，
# 导致"先起 Keycloak 再取 JWKS"死锁。所以这道门必须在这里守着。
JWKS_LEN=$(stack_env_get KEYCLOAK_JWKS | wc -c)
[ "$JWKS_LEN" -gt 50 ] || die "KEYCLOAK_JWKS 为空或过短（${JWKS_LEN} 字符），sync-jwks.sh 可能失败"
echo "  KEYCLOAK_JWKS 长度 ${JWKS_LEN}，非空校验通过"

step "4/5 启动数据库"
docker compose up -d db
stack_wait_healthy techbase-db "Postgres" 300 \
  || die "db 在 300 秒内未就绪，查看: docker logs techbase-db --tail 60"

step "5/5 启动 PostgREST / meta / Studio"
docker compose up -d rest meta studio
stack_wait_healthy techbase-rest "PostgREST" 240 \
  || die "PostgREST 在 240 秒内未就绪，查看: docker logs techbase-rest --tail 60"
if ! stack_wait_healthy techbase-studio "Studio" 240; then
  printf '\033[33m  Studio 未就绪（数据面不受影响）；查看: docker logs techbase-studio --tail 60\033[0m\n' >&2
fi

step "完成"
stack_print_coordinates
cat <<'EOF'

  下一步:
    dotnet run --project src/TechBase.Api            # 启动后端（迁移自动跑）
    ./scripts/bootstrap-keycloak.sh                  # 校验 realm / claim，并实测 token
EOF
