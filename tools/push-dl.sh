#!/usr/bin/env bash
# 把安装包推到官网服务器的 /dl/，并逐个核对 md5
#
#   export DS_PW='服务器密码'
#   bash tools/push-dl.sh release/deepsleep-3.2.4-win-x64.zip release/deepsleep-Setup.exe release/latest.json
#
# 可选环境变量：DS_HOST（默认 154.44.26.91）、DS_USER（默认 root）、DS_DL（默认 /www/wwwroot/deepsleep-web/dl）
# 密码只在环境变量里，不写进任何文件。
set -euo pipefail

HOST="${DS_HOST:-154.44.26.91}"
USER_="${DS_USER:-root}"
DEST="${DS_DL:-/www/wwwroot/deepsleep-web/dl}"

[ "$#" -gt 0 ] || { echo "用法：bash tools/push-dl.sh <文件>..." >&2; exit 1; }
: "${DS_PW:?请先 export DS_PW='服务器密码'}"

for f in "$@"; do
  [ -f "$f" ] || { echo "找不到文件：$f" >&2; exit 1; }
done

# Git Bash 的 mktemp 会返回 C:\... 这种路径，ssh 不认；放项目根目录用相对名
ASKPASS="$(cd "$(dirname "$0")/.." && pwd)/.push-dl.askpass.$$"
printf '#!/bin/sh\necho "$DS_PW"\n' > "$ASKPASS"
chmod +x "$ASKPASS"
export SSH_ASKPASS="$ASKPASS" SSH_ASKPASS_REQUIRE=force DISPLAY="${DISPLAY:-:0}"
trap 'rm -f "$ASKPASS"' EXIT

OPTS=(-o StrictHostKeyChecking=accept-new -o PreferredAuthentications=password
      -o PubkeyAuthentication=no -o NumberOfPasswordPrompts=1 -o ConnectTimeout=20)

bash_str=""
for f in "$@"; do
  echo "→ $(basename "$f")  $(du -h "$f" | cut -f1)"
  scp "${OPTS[@]}" "$f" "$USER_@$HOST:$DEST/"
  bash_str="$bash_str $(basename "$f")"
done

echo "→ 校验"
ssh "${OPTS[@]}" "$USER_@$HOST" "cd $DEST && md5sum$bash_str"

echo "→ 本地"
md5sum "$@"
