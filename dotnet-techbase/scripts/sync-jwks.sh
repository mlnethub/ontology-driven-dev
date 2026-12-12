#!/usr/bin/env bash
# scripts/sync-jwks.sh —— 把 Keycloak realm 的签名公钥与 legacy 对称密钥合并成一份 JWKS，
# 写进 .env 的 KEYCLOAK_JWKS（PostgREST 用它验签）。
#
# ── 为什么必须"合并"而不是"替换" ────────────────────────────────────
# PostgREST 要同时认两类 token：
#   · Keycloak 签发的用户 token（RS256/ES256）→ 用 realm 的签名公钥验
#   · anon / service_role（HS256，用 JWT_SECRET 签）→ 用 oct 密钥验
# 只放 Keycloak 公钥会让未登录请求与 service_role 全线 401；只放 oct 密钥则
# 用户 token 全部验不过。表现都像"Keycloak 配错了"，实际是钥匙配少了。
#
# ── 两个坑 ──────────────────────────────────────────────────────────
#   1. realm 的 JWKS 里同时有 use=sig（签名）与 use=enc（加密，RSA-OAEP）。
#      混入 enc 密钥会让部分验签库"找不到可用算法"而整体拒绝 → 只保留 use=sig。
#   2. KEYCLOAK_JWKS 是**启动时快照**：自托管不会周期去拉 jwks_uri。
#      Keycloak 轮换密钥后必须重跑本脚本并 --force-recreate rest。
#
# 用法:
#   ./scripts/sync-jwks.sh
#   JWKS_URL=http://127.0.0.1:8080/realms/techbase/protocol/openid-connect/certs ./scripts/sync-jwks.sh
set -euo pipefail

cd "$(dirname "$0")/.."

ENV_FILE="${ENV_FILE:-.env}"

env_get() {
  [ -f "$ENV_FILE" ] || return 0
  grep -E "^$1=" "$ENV_FILE" | tail -1 | cut -d= -f2- \
    | sed -e 's/^"//' -e 's/"$//' -e "s/^'//" -e "s/'\$//" | tr -d '\r'
}

if [ -z "${JWKS_URL:-}" ]; then
  KC_HOST="${KEYCLOAK_HOST:-$(env_get KEYCLOAK_HOST)}"
  [ -n "$KC_HOST" ] || { echo "取不到 KEYCLOAK_HOST（.env 里没有）" >&2; exit 1; }
  KC_SCHEME="${KC_SCHEME:-$(env_get KC_SCHEME)}"
  KC_SCHEME="${KC_SCHEME:-http}"
  REALM="${KEYCLOAK_REALM:-$(env_get KEYCLOAK_REALM)}"
  REALM="${REALM:-techbase}"
  KC_HOST="${KC_HOST%/}"
  KC_HOST="${KC_HOST#http://}"; KC_HOST="${KC_HOST#https://}"
  JWKS_URL="${KC_SCHEME}://${KC_HOST}/realms/${REALM}/protocol/openid-connect/certs"
fi

echo "fetching ${JWKS_URL}"
RAW=$(curl -fsS --max-time 10 "$JWKS_URL")

if [ -z "${JWT_SECRET:-}" ]; then
  JWT_SECRET=$(env_get JWT_SECRET)
fi
if [ -z "${JWT_SECRET:-}" ]; then
  echo "错误：取不到 JWT_SECRET（.env 里没有或为空）—— 没有它 anon/service_role 会全部 401。" >&2
  exit 1
fi

RAW="$RAW" JWT_SECRET="$JWT_SECRET" ENV_FILE="$ENV_FILE" python - <<'PY'
import base64, json, os, re, sys

env_file = os.environ["ENV_FILE"]
kc = json.loads(os.environ["RAW"])
secret = os.environ["JWT_SECRET"]

signing = [
    key for key in (kc.get("keys") or [])
    if key.get("kty") != "oct"
    and key.get("use", "sig") == "sig"
    and str(key.get("alg", "")).startswith(("RS", "ES", "PS"))
]
if not signing:
    sys.exit("Keycloak JWKS 里没有可用的签名公钥（需 use=sig 且 alg=RS*/ES*/PS*）")

bad = [k for k in signing if not k.get("kid")]
if bad:
    sys.exit("存在缺 kid 的密钥，Supabase 第三方认证不支持")

# RFC 7517 oct 密钥：k 是原始密钥字节的 base64url（无填充）
legacy = {
    "kty": "oct",
    "k": base64.urlsafe_b64encode(secret.encode("utf-8")).decode().rstrip("="),
    "alg": "HS256",
}

merged = signing + [legacy]
jwks = json.dumps({"keys": merged}, separators=(",", ":"))
if "'" in jwks:
    sys.exit("JWKS 里含单引号，无法安全写入 .env")

line = "KEYCLOAK_JWKS='" + jwks + "'"
try:
    with open(env_file, encoding="utf-8") as f:
        content = f.read()
except FileNotFoundError:
    content = ""

pattern = re.compile(r"^KEYCLOAK_JWKS=.*$", re.M)
if pattern.search(content):
    content = pattern.sub(lambda _: line, content)
else:
    if content and not content.endswith("\n"):
        content += "\n"
    content += line + "\n"

tmp = env_file + ".tmp"
with open(tmp, "w", encoding="utf-8", newline="\n") as f:
    f.write(content)
os.replace(tmp, env_file)

print("merged: %d 个签名公钥 + 1 个 legacy HS256" % len(signing))
print("kid: " + ", ".join(k["kid"][:8] + "/" + k.get("alg", "?") for k in signing))
PY

echo "已写入 .env 的 KEYCLOAK_JWKS。要让它生效必须重建 PostgREST（restart 不重读环境变量）："
echo "  docker compose up -d --force-recreate rest"
