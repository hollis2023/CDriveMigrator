#!/usr/bin/env bash
# 把便携 zip 切成适合聊天发送的分卷（默认每卷 19 MB = 19,000,000 字节），并生成 join.cmd（CRLF、纯 ASCII、检查分卷、合并、SHA256 校验、结尾 pause）与 SHA256SUMS.txt。
# 用法：build/split-package.sh out/CDriveMigrator-0.1.9-win-x64-portable.zip out/split-0.1.9 [part_mb]
set -euo pipefail
ZIP="$1"; OUTDIR="$2"; PART_MB="${3:-19}"
HERE="$(cd "$(dirname "$0")" && pwd)"
TEMPLATE="$HERE/join.cmd.template"
[ -f "$ZIP" ] || { echo "missing $ZIP" >&2; exit 1; }
NAME="$(basename "$ZIP")"
rm -rf "$OUTDIR"; mkdir -p "$OUTDIR"
split -b "$((PART_MB*1000*1000))" -d -a 3 --numeric-suffixes=1 "$ZIP" "$OUTDIR/$NAME."
HASH="$(sha256sum "$ZIP" | cut -d' ' -f1)"
SUFFIXES=""; COPY_ARGS=""; COUNT=0
for f in "$OUTDIR/$NAME".[0-9][0-9][0-9]; do
  s="${f##*.}"; COUNT=$((COUNT+1))
  SUFFIXES="${SUFFIXES:+$SUFFIXES }$s"
  COPY_ARGS="${COPY_ARGS:+$COPY_ARGS + }\"%OUT%.$s\""
done
python3 - "$TEMPLATE" "$OUTDIR/join.cmd" "$NAME" "$HASH" "$SUFFIXES" "$COUNT" "$COPY_ARGS" <<'PY'
import sys
tpl, out, name, h, suf, count, copy = sys.argv[1:8]
t = open(tpl, encoding='ascii').read().replace('\r\n', '\n')
for k, v in {'@OUT@': name, '@EXPECT@': h, '@SUFFIXES@': suf, '@COUNT@': count, '@COPY_ARGS@': copy}.items():
    t = t.replace(k, v)
assert '@' not in t.replace('@echo', ''), 'unreplaced token'
t.encode('ascii')
open(out, 'wb').write(t.replace('\n', '\r\n').encode('ascii'))
PY
( cd "$OUTDIR" && { echo "$HASH  $NAME"; sha256sum "$NAME".[0-9][0-9][0-9]; } > SHA256SUMS.txt )
# 自检：CRLF、ASCII、合并后哈希一致
python3 - "$OUTDIR/join.cmd" <<'PY'
import sys
b = open(sys.argv[1], 'rb').read()
b.decode('ascii')
assert b.count(b'\n') == b.count(b'\r\n') and b.endswith(b'\r\n'), 'join.cmd is not CRLF'
assert b'pause' in b.splitlines()[-2] or b'pause' in b, 'no pause'
PY
GOT="$(cat "$OUTDIR/$NAME".[0-9][0-9][0-9] | sha256sum | cut -d' ' -f1)"
[ "$GOT" = "$HASH" ] || { echo "rejoin hash mismatch" >&2; exit 1; }
echo "OK: $COUNT parts, sha256 $HASH"
ls -l "$OUTDIR"
