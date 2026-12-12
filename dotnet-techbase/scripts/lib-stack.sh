#!/usr/bin/env bash
# scripts/lib-stack.sh —— 公共函数：.env 读取 + 等待容器健康 / HTTP 就绪。
# 被 start-stack.sh 与 wait-for-stack.sh 复用（source，不单独执行）。

# 从 .env 读一个键（去引号、去 CR）。不 source .env：值里有空格时会被当命令执行。
stack_env_get() {
  [ -f .env ] || return 0
  grep -E "^$1=" .env | tail -1 | cut -d= -f2- \
    | sed -e 's/^"//' -e 's/"$//' -e "s/^'//" -e "s/'$//" | tr -d '\r'
}

# 容器健康状态：healthy / starting / unhealthy / running（无 healthcheck）/ 空（容器不存在）
stack_health() {
  docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$1" 2>/dev/null
}

# stack_wait_healthy <container> <label> [timeout]
stack_wait_healthy() {
  local c="$1" label="$2" timeout="${3:-240}" waited=0 st streak=0
  printf '  %-12s' "$label"
  while [ "$waited" -lt "$timeout" ]; do
    st=$(stack_health "$c")
    case "$st" in
      healthy) echo " healthy"; return 0 ;;
      running) echo " running（无 healthcheck）"; return 0 ;;
      unhealthy)
        streak=$((streak + 1))
        # 启动期 unhealthy 是正常的（首次初始化要跑几十个 init-script），
        # 连续 40 次（约 80 秒）仍 unhealthy 才判失败。
        if [ "$streak" -ge 40 ]; then
          echo " 持续 unhealthy"
          return 1
        fi
        printf '!'
        ;;
      '') echo " 容器不存在（$c）"; return 1 ;;
      *) streak=0; printf '.' ;;
    esac
    sleep 2
    waited=$((waited + 2))
  done
  echo " 超时（${timeout}s，最后状态：$(stack_health "$c")）"
  return 1
}

# stack_wait_http <url> <label> [timeout]
stack_wait_http() {
  local url="$1" label="$2" timeout="${3:-240}" waited=0
  printf '  %-12s' "$label"
  while [ "$waited" -lt "$timeout" ]; do
    if curl -fsS --max-time 3 "$url" >/dev/null 2>&1; then
      echo " ready"
      return 0
    fi
    printf '.'
    sleep 2
    waited=$((waited + 2))
  done
  echo " 超时（${timeout}s）"
  return 1
}

# 打印栈坐标（读 .env 的端口）
stack_print_coordinates() {
  local pg_port rest_port studio_port kc_port realm kc_scheme kc_host
  pg_port=$(stack_env_get POSTGRES_HOST_PORT); pg_port="${pg_port:-54322}"
  rest_port=$(stack_env_get REST_HOST_PORT); rest_port="${rest_port:-8000}"
  studio_port=$(stack_env_get STUDIO_HOST_PORT); studio_port="${studio_port:-3000}"
  kc_port=$(stack_env_get KEYCLOAK_HOST_PORT); kc_port="${kc_port:-8081}"
  kc_scheme=$(stack_env_get KC_SCHEME); kc_scheme="${kc_scheme:-http}"
  kc_host=$(stack_env_get KEYCLOAK_HOST); kc_host="${kc_host:-localhost:${kc_port}}"
  realm=$(stack_env_get KEYCLOAK_REALM); realm="${realm:-techbase}"

  cat <<EOF

  Postgres    localhost:${pg_port}  db=postgres  schema=techbase  user=postgres
  PostgREST   http://localhost:${rest_port}/rest/v1   （Bearer = Keycloak token）
  Studio      http://localhost:${studio_port}
  Keycloak    ${kc_scheme}://${kc_host}  realm=${realm}
  issuer      ${kc_scheme}://${kc_host}/realms/${realm}
EOF
}
