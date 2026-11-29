#!/usr/bin/env bash
# 在官网上执行一条命令（密码从环境变量 DS_PW 读，不落盘）
#
#   export DS_PW='...'
#   bash tools/dssh.sh 'ls -la /opt'
#
# 也支持推送文件：bash tools/dssh.sh --put 本地文件 /远程路径
set -euo pipefail

HOST="${DS_HOST:-154.44.26.91}"
USER_="${DS_USER:-root}"
: "${DS_PW:?请先 export DS_PW='服务器密码'}"

ASKPASS="$(mktemp)"
printf '#!/bin/sh\necho "$DS_PW"\n' > "$ASKPASS"
chmod +x "$ASKPASS"
export SSH_ASKPASS="$ASKPASS" SSH_ASKPASS_REQUIRE=force DISPLAY="${DISPLAY:-:0}"
trap 'rm -f "$ASKPASS"' EXIT

OPTS=(-o StrictHostKeyChecking=accept-new -o PreferredAuthentications=password
      -o PubkeyAuthentication=no -o NumberOfPasswordPrompts=1 -o ConnectTimeout=20)

if [ "${1:-}" = "--put" ]; then
  shift
  scp "${OPTS[@]}" "$1" "$USER_@$HOST:$2"
else
  ssh "${OPTS[@]}" "$USER_@$HOST" "$@"
fi
