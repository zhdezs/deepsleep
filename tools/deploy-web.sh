#!/usr/bin/env bash
# 把本地 web/ 部署到官网服务器（整目录覆盖，安装包 dl/ 不动）
#
#   export DS_PW='服务器密码'
#   bash tools/deploy-web.sh
#
# 可选环境变量：DS_HOST（默认 154.44.26.91）、DS_USER（默认 root）
# 密码只在环境变量里，不写进任何文件。
set -euo pipefail

HOST="${DS_HOST:-154.44.26.91}"
USER_="${DS_USER:-root}"
DEST="${DS_DEST:-/www/wwwroot/deepsleep-web}"
SRC="$(cd "$(dirname "$0")/.." && pwd)/web"

[ -d "$SRC" ] || { echo "找不到 web 目录：$SRC" >&2; exit 1; }
: "${DS_PW:?请先 export DS_PW='服务器密码'}"

ASKPASS="$(mktemp)"
printf '#!/bin/sh\necho "$DS_PW"\n' > "$ASKPASS"
chmod +x "$ASKPASS"
export SSH_ASKPASS="$ASKPASS" SSH_ASKPASS_REQUIRE=force DISPLAY="${DISPLAY:-:0}"
trap 'rm -f "$ASKPASS"' EXIT

OPTS=(-o StrictHostKeyChecking=accept-new -o PreferredAuthentications=password
      -o PubkeyAuthentication=no -o NumberOfPasswordPrompts=1 -o ConnectTimeout=20)

TMP="$(cd "$(dirname "$0")/.." && pwd)/.deploy-web.tgz"
trap 'rm -f "$ASKPASS" "$TMP"' EXIT

echo "→ 打包 $SRC"
tar -C "$SRC" -czf "$TMP" .

echo "→ 上传 $(du -h "$TMP" | cut -f1)"
scp "${OPTS[@]}" "$TMP" "$USER_@$HOST:/tmp/deepsleep-web.tgz"

echo "→ 解压到 $DEST"
ssh "${OPTS[@]}" "$USER_@$HOST" "mkdir -p $DEST && tar -C $DEST -xzf /tmp/deepsleep-web.tgz && rm -f /tmp/deepsleep-web.tgz && echo '✓ 已部署'"

echo "→ 校验首页"
curl -s -o /dev/null -w "   http://$HOST/  → %{http_code}  %{size_download}B\n" --noproxy '*' --max-time 20 "http://$HOST/"
