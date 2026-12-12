#!/usr/bin/env bash
# scripts/wait-for-stack.sh —— 等底座栈就绪
#
# 用法：./scripts/wait-for-stack.sh [超时秒数，默认 240]
#
# 判定依据：
#   · db / rest —— 容器 healthcheck 状态（compose 里已配）
#   · keycloak —— 镜像内没有 curl/wget，容器 healthcheck 不可用，
#     所以从宿主机探**管理口** /health/ready（9000，不是 8081；探 8081 永远 404）
#   · studio —— 只告警：它不影响数据面，SQL Editor 起不来不该拦住后端
set -uo pipefail
cd "$(dirname "$0")/.."
# shellcheck source=scripts/lib-stack.sh
. "$(dirname "$0")/lib-stack.sh"

TIMEOUT="${1:-240}"

KC_MGMT=$(stack_env_get KEYCLOAK_MGMT_PORT); KC_MGMT="${KC_MGMT:-9000}"

printf '\n== 等待栈就绪（超时 %ss）==\n' "$TIMEOUT"

stack_wait_healthy techbase-db "Postgres" "$TIMEOUT" || exit 1
stack_wait_http "http://127.0.0.1:${KC_MGMT}/health/ready" "Keycloak" "$TIMEOUT" || exit 1
stack_wait_healthy techbase-rest "PostgREST" "$TIMEOUT" || exit 1
if ! stack_wait_healthy techbase-studio "Studio" "$TIMEOUT"; then
  printf '  [WARN] Studio 未就绪（数据面不受影响）；查看: docker logs techbase-studio --tail 60\n' >&2
fi

printf '\n== 就绪 ==\n'
stack_print_coordinates
printf '\n'
