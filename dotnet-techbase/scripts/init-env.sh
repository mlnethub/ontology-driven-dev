#!/usr/bin/env bash
# scripts/init-env.sh —— 生成 .env：随机化密钥，并用 JWT_SECRET 重签 ANON_KEY / SERVICE_ROLE_KEY。
#
# 用法:
#   ./scripts/init-env.sh            # 生成 .env（已存在则拒绝，防误覆盖）
#   ./scripts/init-env.sh --force    # 强制重新生成（会作废现有数据库与已签发的 token）
#
# 关键点：
#   1. ANON_KEY / SERVICE_ROLE_KEY 必须用新的 JWT_SECRET 重签。抄来的 key 配自己的
#      secret 必然验签失败，而 PostgREST 只报 "invalid apikey"，极难定位。
#   2. 生成后自检：无重复键、两把 key 能用 JWT_SECRET 验签通过、role 正确。
set -euo pipefail

cd "$(dirname "$0")/.."

TEMPLATE="${TEMPLATE:-.env.example}"
ENV_FILE="${ENV_FILE:-.env}"
FORCE="${1:-}"

[ -f "$TEMPLATE" ] || { echo "找不到 $TEMPLATE" >&2; exit 1; }

if [ -f "$ENV_FILE" ] && [ "$FORCE" != "--force" ]; then
  echo "$ENV_FILE 已存在，拒绝覆盖。"
  echo "  想重新生成请加 --force —— 注意会作废现有数据库与已签发的 token。"
  exit 0
fi

# 逐个试：Windows 上的 `python3` 常常是 App Execution Alias 桩（调用即退出 49），
# 所以必须实际跑一次确认可用，不能只看 command -v。
PY=""
for cand in python3 python py; do
  if command -v "$cand" >/dev/null 2>&1 && "$cand" -c 'import sys; sys.exit(0)' >/dev/null 2>&1; then
    PY="$cand"
    break
  fi
done
[ -n "$PY" ] || { echo "需要可用的 python3 / python 来生成密钥" >&2; exit 1; }

"$PY" - "$TEMPLATE" "$ENV_FILE" <<'PY'
import base64, hashlib, hmac, json, re, secrets, string, sys, time

tpl_path, out_path = sys.argv[1], sys.argv[2]
text = open(tpl_path, encoding="utf-8").read()


def rand(n):
    return secrets.token_urlsafe(n)


def alnum(n):
    alphabet = string.ascii_letters + string.digits
    return "".join(secrets.choice(alphabet) for _ in range(n))


jwt_secret = rand(48)


def b64(raw):
    return base64.urlsafe_b64encode(raw).decode().rstrip("=")


def sign(role):
    now = int(time.time())
    header = b64(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode())
    payload = b64(json.dumps({
        "iss": "techbase",
        "iat": now,
        # 10 年：轮换只能重新生成 .env（与官方自托管示例同样长期有效）
        "exp": now + 60 * 60 * 24 * 365 * 10,
        "role": role,
    }, separators=(",", ":")).encode())
    sig = hmac.new(jwt_secret.encode(), f"{header}.{payload}".encode(), hashlib.sha256).digest()
    return f"{header}.{payload}.{b64(sig)}"


values = {
    "POSTGRES_PASSWORD": alnum(32),
    "JWT_SECRET": jwt_secret,
    "PG_META_CRYPTO_KEY": alnum(32),
    "KEYCLOAK_ADMIN_PASSWORD": alnum(18),
    "KEYCLOAK_DB_PASSWORD": alnum(24),
    "ANON_KEY": sign("anon"),
    "SERVICE_ROLE_KEY": sign("service_role"),
}

for key, val in values.items():
    line = f"{key}={val}"
    pattern = re.compile(r"^%s=.*$" % re.escape(key), re.M)
    if pattern.search(text):
        text = pattern.sub(lambda _: line, text, count=1)
    else:
        if text and not text.endswith("\n"):
            text += "\n"
        text += line + "\n"

with open(out_path, "w", encoding="utf-8", newline="\n") as f:
    f.write(text)

# ── 自检 ────────────────────────────────────────────────────────────────
fail = 0
keys = re.findall(r"^([A-Za-z_][A-Za-z0-9_]*)=", text, re.M)
dups = sorted({k for k in keys if keys.count(k) > 1})
if dups:
    print("  [FAIL] 存在重复键（后者覆盖前者，可能让密钥变空）：%s" % ", ".join(dups))
    fail = 1
else:
    print("  [OK]   无重复键")

for name, role in (("ANON_KEY", "anon"), ("SERVICE_ROLE_KEY", "service_role")):
    token = values[name]
    parts = token.split(".")
    want = b64(hmac.new(jwt_secret.encode(), f"{parts[0]}.{parts[1]}".encode(), hashlib.sha256).digest())
    body = parts[1] + "=" * (-len(parts[1]) % 4)
    payload = json.loads(base64.urlsafe_b64decode(body))
    good = want == parts[2] and payload.get("role") == role
    print("  [%s] %s 用 JWT_SECRET 验签%s，role=%s"
          % ("OK" if good else "FAIL", name, "通过" if want == parts[2] else "失败", payload.get("role")))
    fail = fail or (0 if good else 1)

sys.exit(1 if fail else 0)
PY

echo
echo "已生成 $ENV_FILE"
echo "下一步："
echo "  ./scripts/start-stack.sh            # Keycloak → JWKS → db → PostgREST / Studio"
echo "  ./scripts/bootstrap-keycloak.sh     # 幂等校验 realm / Organization / claim，并实测 token"
echo
echo "上线前必改："
echo "  - KEYCLOAK_ADMIN_PASSWORD（已随机生成，建议记进密钥库）"
echo "  - realm 导入后改 4 个演示账号口令（infra/keycloak/realm-techbase.json）"
echo "  - KEYCLOAK_HOST 及对外地址换成真实域名（必须 HTTPS）"
