#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
here="$PWD"
repo="$(cd .. && pwd)"
out="$here/dist"
stage="$(mktemp -d)"
trap 'rm -rf "$stage"' EXIT
mkdir -p "$out" "$stage/x86_64" "$stage/shared"
# Alpine NativeAOT + musl static link: no dependency on the NAS's glibc or installed .NET.
docker run --rm --platform linux/amd64 \
    -e BUILD_UID="$(id -u)" -e BUILD_GID="$(id -g)" \
    -v "$repo:/src" -v "$stage/x86_64:/out" \
    -w /src/QNAP \
    mcr.microsoft.com/dotnet/sdk:10.0-alpine sh -ec '
        apk add --no-cache clang build-base cmake ninja zlib-dev zlib-static openssl-dev openssl-libs-static
        dotnet publish QnapTargets.csproj -c Release -r linux-musl-x64 -o /out
        rm -f /out/*.dbg /out/*.pdb
        ISCSI_TARGETS_CONFIG_DIR=/tmp/iscsi-test /out/iSCSI-Bridge-QNAP --self-test
        chown -R "$BUILD_UID:$BUILD_GID" /out
    '
# Refuse to package a binary with a dynamic interpreter or dependencies.
if readelf -l "$stage/x86_64/iSCSI-Bridge-QNAP" | grep -q INTERP; then echo "Not a static executable" >&2; exit 1; fi
if readelf -d "$stage/x86_64/iSCSI-Bridge-QNAP" | grep -q NEEDED; then echo "Dynamic dependencies detected" >&2; exit 1; fi
testdir="$(mktemp -d)"
ISCSI_TARGETS_CONFIG_DIR="$testdir" "$stage/x86_64/iSCSI-Bridge-QNAP" --self-test
rm -rf "$testdir"
cp qpkg.cfg package_routines "$stage/"
cp shared/IscsiTargetsQnap.sh "$stage/shared/"
chmod 755 "$stage/shared/IscsiTargetsQnap.sh" "$stage/x86_64/iSCSI-Bridge-QNAP"
sh -n "$stage/shared/IscsiTargetsQnap.sh"
# QDK 2.5.3 uses dd count= on a pipe without full-block reads, which can
# truncate the compressed payload. Build with a private copy of qbuild whose
# generated installer reads the exact byte length instead. Do not modify the
# system QDK installation or post-edit the resulting QPKG header.
qbuild_real="$(readlink -f "$(command -v qbuild)")"
python3 - "$qbuild_real" "$stage/qbuild-fixed" <<'PY'
from pathlib import Path
import sys
source, dest = map(Path, sys.argv[1:])
text = source.read_text()
old = r'| /bin/cat | /bin/dd bs=1024 count=$((($data_len + 1023) / 1024)) of=\$_EXTRACT_DIR/$QDK_COMPRESS_FILE || exit 1'
new = r'| head -c $data_len > "\$_EXTRACT_DIR/$QDK_COMPRESS_FILE" || exit 1'
assert text.count(old) == 1, "Unexpected QDK installer template; review exact-byte extraction patch"
text = text.replace(old, new)
old_check = r'''[ -f /usr/local/bin/python ] && /usr/local/bin/python -c "with open('\$_EXTRACT_DIR/$QDK_COMPRESS_FILE', 'rw+') as f: f.seek($data_len); f.truncate()"'''
new_check = r'''[ "\$(wc -c < "\$_EXTRACT_DIR/$QDK_COMPRESS_FILE")" -eq $data_len ] || exit 1'''
assert text.count(old_check) == 1, "Unexpected QDK length check"
text = text.replace(old_check, new_check)
dest.write_text(text)
PY
chmod 755 "$stage/qbuild-fixed"
# Preserve the original tool's resource lookup, even though its script is copied.
export QDK_PATH="$(dirname "$(dirname "$qbuild_real")")"
mkdir -p "$stage/packages"
(cd "$stage" && "$stage/qbuild-fixed" --gzip --build-arch x86_64 --build-dir "$stage/packages")
mapfile -t packages < <(find "$stage/packages" -maxdepth 1 -type f -name '*.qpkg' -size +0c)
[ "${#packages[@]}" -eq 1 ] || { echo "Expected exactly one QPKG" >&2; exit 1; }
pkg="${packages[0]}"
mkdir -p "$stage/payload"
# Verify using exact offsets recorded in the package itself, not the vendor
# qbuild --extract helper (which uses the old pipe/short-read algorithm).
python3 "$here/Verify-Qpkg.py" "$pkg" "$stage/payload"
test -x "$stage/payload/iSCSI-Bridge-QNAP"
test -x "$stage/payload/IscsiTargetsQnap.sh"
cmp "$stage/x86_64/iSCSI-Bridge-QNAP" "$stage/payload/iSCSI-Bridge-QNAP"
cmp "$stage/shared/IscsiTargetsQnap.sh" "$stage/payload/IscsiTargetsQnap.sh"
sh -n "$stage/payload/IscsiTargetsQnap.sh"
ISCSI_TARGETS_CONFIG_DIR="$stage/test-config" "$stage/payload/iSCSI-Bridge-QNAP" --self-test
python3 "$here/Test-Package.py" "$stage/payload/iSCSI-Bridge-QNAP"
cp "$pkg" "$out/"
sha256sum "$out/$(basename "$pkg")"

