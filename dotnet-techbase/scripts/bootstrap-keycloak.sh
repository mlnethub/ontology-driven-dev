#!/usr/bin/env bash
# scripts/bootstrap-keycloak.sh —— 幂等补齐/校验 Keycloak 侧配置，并实测 4 个演示账号的 token。
#
# 为什么需要它：
#   * realm JSON 是 :ro 挂载，`--import-realm` 对**已存在**的 realm 直接跳过，
#     改了 JSON 不会自动生效；
#   * Organization 成员关系、audience mapper、default client scope 都需要
#     「确保存在」的语义（幂等），而不是「导入一次就完事」。
#
# 做什么（全部幂等，可重复执行）：
#   1. 确保 realm `techbase` 存在；
#   2. 确保 Organization alias=acme 存在（并报告它的真实 id）；
#   3. 确保 4 个演示账号（admin/sales/cmanager/gm）都在该 Organization 里；
#   4. 确保 techbase-spa 的 defaultClientScopes 含 organization 与 supabase-claims
#      （后者硬编码 role=authenticated —— PostgREST 靠这个 claim 决定数据库角色，
#        没有它请求会回落 anon，RLS 策略一条都不匹配），且带 aud=techbase-api mapper；
#   5. 用 password grant 给 4 个账号各取一次 token，解码 payload 断言
#      aud / sub / organization / role。
#
# 用法：./scripts/bootstrap-keycloak.sh
# 前置：栈已起来（./scripts/start-stack.sh）

set -uo pipefail
cd "$(dirname "$0")/.."
# shellcheck source=scripts/lib-stack.sh
. "$(dirname "$0")/lib-stack.sh"

REALM="${TECHBASE_REALM:-$(stack_env_get KEYCLOAK_REALM)}"; REALM="${REALM:-techbase}"
ORG_ALIAS="${TECHBASE_DEFAULT_ORG_ALIAS:-$(stack_env_get TECHBASE_DEFAULT_ORG_ALIAS)}"; ORG_ALIAS="${ORG_ALIAS:-acme}"
ORG_ID_EXPECTED="${TECHBASE_DEFAULT_ORG_ID:-$(stack_env_get TECHBASE_DEFAULT_ORG_ID)}"
ORG_ID_EXPECTED="${ORG_ID_EXPECTED:-11111111-2222-3333-4444-555555555555}"
KC_PORT=$(stack_env_get KEYCLOAK_HOST_PORT); KC_PORT="${KC_PORT:-8081}"
KC_URL="${KEYCLOAK_URL:-http://localhost:${KC_PORT}}"
ADMIN_USER="${KEYCLOAK_ADMIN:-$(stack_env_get KEYCLOAK_ADMIN)}"; ADMIN_USER="${ADMIN_USER:-admin}"
ADMIN_PASS="${KEYCLOAK_ADMIN_PASSWORD:-$(stack_env_get KEYCLOAK_ADMIN_PASSWORD)}"
SPA_CLIENT="${TECHBASE_SPA_CLIENT:-techbase-spa}"
API_AUDIENCE="${TECHBASE_API_AUDIENCE:-techbase-api}"
CLAIMS_SCOPE="${TECHBASE_CLAIMS_SCOPE:-supabase-claims}"

# 演示账号：用户名=密码
USERS="admin:admin123 sales:123456 cmanager:123456 gm:123456"

TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT

say()  { printf '  %s\n' "$1"; }
warn() { printf '  [WARN] %s\n' "$1" >&2; }
die()  { printf '  [FAIL] %s\n' "$1" >&2; exit 1; }

# ── admin token ────────────────────────────────────────────────────────
TOKEN=$(curl -fsS --max-time 20 -X POST "${KC_URL}/realms/master/protocol/openid-connect/token" \
  -d grant_type=password -d client_id=admin-cli \
  -d "username=${ADMIN_USER}" -d "password=${ADMIN_PASS}" \
  | grep -o '"access_token":"[^"]*"' | head -1 | cut -d'"' -f4) \
  || die "取 admin token 失败（Keycloak 未就绪或凭据不对）"
[ -n "$TOKEN" ] || die "admin token 为空"

adm() { # method path [body] -> http code；响应体落在 $TMP/body
  local method="$1" path="$2" body="${3:-}"
  local args=(-sS --max-time 30 -o "$TMP/body" -w '%{http_code}' -X "$method"
    -H "Authorization: Bearer ${TOKEN}" -H 'Content-Type: application/json')
  [ -n "$body" ] && args+=(-d "$body")
  args+=("${KC_URL}/admin/realms/${REALM}${path}")
  curl "${args[@]}"
}

b64url_decode() { # stdin base64url -> stdout raw
  local s
  s=$(tr '_-' '/+')
  case $((${#s} % 4)) in 2) s="${s}==" ;; 3) s="${s}=" ;; esac
  printf '%s' "$s" | base64 -d 2>/dev/null || printf '%s' "$s" | base64 -D 2>/dev/null
}

jwt_payload() { printf '%s' "$1" | cut -d. -f2 | b64url_decode; }

printf '\n== 1 realm ==\n'
CODE=$(adm GET "")
[ "$CODE" = "200" ] || die "realm ${REALM} 不存在（HTTP $CODE）——先 ./scripts/start-stack.sh 让它导入"
say "realm ${REALM} 存在"

printf '\n== 2 Organization ==\n'
CODE=$(adm GET "/organizations?max=100")
[ "$CODE" = "200" ] || die "读 organizations 失败（HTTP $CODE）——organizationsEnabled 开了吗？"
ORG_ID=$(grep -o '"id":"[0-9a-fA-F-]\{36\}"' "$TMP/body" | head -1 | cut -d'"' -f4)
[ -n "$ORG_ID" ] || die "realm 里没有任何 Organization（realm JSON 的 organizations[] 没导进来？）"
adm GET "/organizations/${ORG_ID}" >/dev/null
ORG_NAME=$(grep -o '"alias":"[^"]*"' "$TMP/body" | head -1 | cut -d'"' -f4)
say "Organization id=${ORG_ID} alias=${ORG_NAME}（期望 alias=${ORG_ALIAS}）"
if [ "$ORG_ID" != "$ORG_ID_EXPECTED" ]; then
  warn "Organization id 与 TECHBASE_DEFAULT_ORG_ID 不一致：期望 ${ORG_ID_EXPECTED}，实际 ${ORG_ID}"
  warn "Keycloak 只会按导入 JSON 里的 id 建 Organization；改 id 需要清掉 keycloak 卷重新导入"
fi

printf '\n== 3 成员 ==\n'
for entry in $USERS; do
  u=${entry%%:*}
  CODE=$(adm GET "/users?username=${u}&exact=true")
  UID_=$(grep -o '"id":"[0-9a-fA-F-]\{36\}"' "$TMP/body" | head -1 | cut -d'"' -f4)
  [ -n "$UID_" ] || { warn "用户 ${u} 不存在（realm 导入失败？）"; continue; }
  adm GET "/organizations/${ORG_ID}/members?max=200" >/dev/null
  if grep -q "$UID_" "$TMP/body"; then
    say "${u}: 已是成员"
  else
    CODE=$(adm POST "/organizations/${ORG_ID}/members" "\"${UID_}\"")
    case "$CODE" in
      2*) say "${u}: 已加入 Organization" ;;
      409) say "${u}: 已是成员" ;;
      *) warn "${u}: 加入失败（HTTP $CODE）" ;;
    esac
  fi
done

printf '\n== 4 techbase-spa 的 scope / mapper ==\n'
CODE=$(adm GET "/clients?clientId=${SPA_CLIENT}")
CID=$(grep -o '"id":"[0-9a-fA-F-]\{36\}"' "$TMP/body" | head -1 | cut -d'"' -f4)
[ -n "$CID" ] || die "client ${SPA_CLIENT} 不存在"

scope_id() { # name -> id（从最近一次 $TMP/body 里找）
  tr '{' '\n' < "$TMP/body" | grep "\"name\":\"$1\"" \
    | grep -o '"id":"[0-9a-fA-F-]\{36\}"' | head -1 | cut -d'"' -f4
}

ensure_default_scope() { # scope_name
  local name="$1" sid code
  adm GET "/clients/${CID}/default-client-scopes" >/dev/null
  if grep -q "\"name\":\"${name}\"" "$TMP/body"; then
    say "defaultClientScopes 含 ${name} ✓"
    return 0
  fi

  adm GET "/client-scopes" >/dev/null
  sid=$(scope_id "$name")
  if [ -z "$sid" ] && [ "$name" = "$CLAIMS_SCOPE" ]; then
    # realm 是旧版本导入的、JSON 里还没有这个 scope：按 JSON 的定义补建
    code=$(adm POST "/client-scopes" '{"name":"'"${name}"'","description":"Supabase 数据面角色 claim：role=authenticated","protocol":"openid-connect","attributes":{"include.in.token.scope":"true","display.on.consent.screen":"false"},"protocolMappers":[{"name":"role-hardcoded","protocol":"openid-connect","protocolMapper":"oidc-hardcoded-claim-mapper","consentRequired":false,"config":{"claim.name":"role","claim.value":"authenticated","jsonType.label":"String","access.token.claim":"true","id.token.claim":"false","userinfo.token.claim":"false"}}]}')
    case "$code" in
      2*) say "补建 client scope ${name} ✓" ;;
      *) warn "补建 client scope ${name} 失败（HTTP $code）"; return 1 ;;
    esac
    adm GET "/client-scopes" >/dev/null
    sid=$(scope_id "$name")
  fi

  if [ -z "$sid" ]; then
    warn "realm 里没有名为 ${name} 的 client scope（Organizations 特性开了吗？）"
    return 1
  fi

  code=$(adm PUT "/clients/${CID}/default-client-scopes/${sid}")
  [ "$code" = "204" ] && say "defaultClientScopes 补上 ${name} ✓" || warn "补 ${name} 失败（HTTP $code）"
}

ensure_default_scope "organization"
ensure_default_scope "$CLAIMS_SCOPE"

adm GET "/clients/${CID}/protocol-mappers/models" >/dev/null
if grep -q "\"included.custom.audience\":\"${API_AUDIENCE}\"" "$TMP/body"; then
  say "protocolMappers 含 aud=${API_AUDIENCE} ✓"
else
  CODE=$(adm POST "/clients/${CID}/protocol-mappers/models" \
    '{"name":"aud-'"${API_AUDIENCE}"'","protocol":"openid-connect","protocolMapper":"oidc-audience-mapper","consentRequired":false,"config":{"included.custom.audience":"'"${API_AUDIENCE}"'","access.token.claim":"true","id.token.claim":"false"}}')
  case "$CODE" in 2*) say "补上 aud=${API_AUDIENCE} mapper ✓" ;; *) warn "补 audience mapper 失败（HTTP $CODE）" ;; esac
fi

printf '\n== 5 token 实测 ==\n'
FAIL=0
for entry in $USERS; do
  u=${entry%%:*}; p=${entry#*:}
  RESP=$(curl -fsS --max-time 20 -X POST "${KC_URL}/realms/${REALM}/protocol/openid-connect/token" \
    -d grant_type=password -d client_id="${SPA_CLIENT}" \
    -d "username=${u}" -d "password=${p}" \
    -d 'scope=openid profile email organization') || { warn "${u}: 取 token 失败"; FAIL=1; continue; }
  T=$(printf '%s' "$RESP" | grep -o '"access_token":"[^"]*"' | head -1 | cut -d'"' -f4)
  [ -n "$T" ] || { warn "${u}: token 为空 → $(printf '%s' "$RESP" | head -c 200)"; FAIL=1; continue; }
  PL=$(jwt_payload "$T")
  AUD=$(printf '%s' "$PL" | tr ',' '\n' | grep -m1 '"aud"' | cut -d'"' -f4)
  SUB=$(printf '%s' "$PL" | tr ',' '\n' | grep -m1 '"sub"' | cut -d'"' -f4)
  ROLE=$(printf '%s' "$PL" | tr ',' '\n' | grep -m1 '"role"' | cut -d'"' -f4)
  ORG=$(printf '%s' "$PL" | grep -o '"organization":{[^}]*}' | head -1)
  say "${u}: aud=${AUD} sub=${SUB} role=${ROLE:-<无>}"
  say "    ${ORG}"
  case "$AUD" in *"${API_AUDIENCE}"*) ;; *) warn "${u}: aud 不含 ${API_AUDIENCE}"; FAIL=1 ;; esac
  case "$ORG" in *"${ORG_ID}"*) ;; *) warn "${u}: organization claim 里没有 ${ORG_ID}"; FAIL=1 ;; esac
  if [ "$ROLE" != "authenticated" ]; then
    warn "${u}: role claim 不是 authenticated（PostgREST 会回落 anon，RLS 不生效）"
    FAIL=1
  fi
done

printf '\n'
[ "$FAIL" = "0" ] && say "全部通过" || { warn "有断言未通过"; exit 1; }
