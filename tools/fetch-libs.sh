#!/usr/bin/env bash
set -euo pipefail

# Fetch the 4 official PEAK DLLs via DepotDownloader (only those files, not the whole game).
# Usage:
#   STEAM_USERNAME=account STEAM_PASSWORD=password bash tools/fetch-libs.sh
#   STEAM_USERNAME=account STEAM_REFRESH_TOKEN=token bash tools/fetch-libs.sh   # no password / no Guard code needed
#   PEAK_QR=1 bash tools/fetch-libs.sh                                        # scan QR with Steam mobile app
# Optional env: PEAK_MANIFEST=<manifestId>, DEPOTDOWNLOADER=<path>, DEPOTDOWNLOADER_VERSION=3.4.0

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
LIBS="$ROOT/libs"
VERSION="${DEPOTDOWNLOADER_VERSION:-3.4.0}"
APP_ID="${PEAK_APP_ID:-3527290}"
DEPOT_ID="${PEAK_DEPOT_ID:-3527291}"
MANIFEST="${PEAK_MANIFEST:-}"
QR="${PEAK_QR:-0}"

DD="${DEPOTDOWNLOADER:-}"
if [ -z "$DD" ]; then
  DD="$(command -v DepotDownloader || true)"
fi
if [ -z "$DD" ]; then
  CACHE="${XDG_CACHE_HOME:-$HOME/.cache}/DepotDownloader-$VERSION"
  BIN="$CACHE/DepotDownloader"
  if [ ! -x "$BIN" ]; then
    mkdir -p "$CACHE"
    URL="https://github.com/SteamRE/DepotDownloader/releases/download/DepotDownloader_${VERSION}/DepotDownloader-linux-x64.zip"
    echo "Downloading DepotDownloader $VERSION ..."
    curl -fL --retry 3 -o "$CACHE/dd.zip" "$URL"
    if command -v unzip >/dev/null 2>&1; then
      unzip -oq "$CACHE/dd.zip" -d "$CACHE"
    else
      python3 -m zipfile -e "$CACHE/dd.zip" "$CACHE"
    fi
    chmod +x "$BIN" 2>/dev/null || true
    rm -f "$CACHE/dd.zip"
  fi
  DD="$BIN"
fi

if [ "$QR" != "1" ] && [ -z "${STEAM_USERNAME:-}" ]; then
  echo "Usage:"
  echo "  STEAM_USERNAME=account STEAM_PASSWORD=password bash tools/fetch-libs.sh"
  echo "  STEAM_USERNAME=account STEAM_REFRESH_TOKEN=token bash tools/fetch-libs.sh   (no password needed)"
  echo "  or: PEAK_QR=1 bash tools/fetch-libs.sh   (scan QR with Steam mobile app)"
  echo "Optional: PEAK_MANIFEST=<id> DEPOTDOWNLOADER=<path>"
  exit 2
fi

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
OUT="$WORK/download"
mkdir -p "$OUT"
cat > "$WORK/files.txt" <<'EOF'
PEAK_Data/Managed/UnityEngine.dll
PEAK_Data/Managed/UnityEngine.CoreModule.dll
PEAK_Data/Managed/PhotonRealtime.dll
PEAK_Data/Managed/Photon3Unity3D.dll
EOF

ARGS=(-app "$APP_ID" -depot "$DEPOT_ID" -os windows -osarch 64 -filelist "$WORK/files.txt" -dir "$OUT")
if [ -n "$MANIFEST" ]; then ARGS+=(-manifest "$MANIFEST"); fi

if [ "$QR" = "1" ]; then
  ARGS+=(-qr)
elif [ -n "${STEAM_REFRESH_TOKEN:-}" ]; then
  # Seed DepotDownloader's IsolatedStorage account.config (protobuf-deflate) with the refresh token,
  # then log in via -username + -remember-password (no password / Steam Guard prompt).
  ISO_ROOT="${XDG_DATA_HOME:-$HOME/.local/share}/IsolatedStorage"
  ISO="$(find "$ISO_ROOT" -maxdepth 6 -type d -name AssemFiles 2>/dev/null | head -1 || true)"
  if [ -z "$ISO" ]; then
    "$DD" -V >/dev/null 2>&1 || true
    ISO="$(find "$ISO_ROOT" -maxdepth 6 -type d -name AssemFiles 2>/dev/null | head -1 || true)"
  fi
  if [ -z "$ISO" ]; then
    echo "Cannot locate DepotDownloader IsolatedStorage AssemFiles directory" >&2
    exit 1
  fi
  python3 - "$ISO" <<'PY'
import sys, zlib
files_dir = sys.argv[1]
acct = __import__('os').environ['STEAM_USERNAME'].encode()
tok = __import__('os').environ['STEAM_REFRESH_TOKEN'].encode()
def ld(tag, data):
    out = bytes([tag]); n = len(data)
    while True:
        b = n & 0x7f; n >>= 7
        out += bytes([b | 0x80]) if n else bytes([b])
        if not n: break
    return out + data
entry = ld(0x0a, acct) + ld(0x12, tok)
msg = ld(0x22, entry)
co = zlib.compressobj(9, zlib.DEFLATED, -15)
raw = co.compress(msg) + co.flush()
with open(files_dir + '/account.config', 'wb') as f:
    f.write(raw)
print('Seeded DepotDownloader token for', acct.decode())
PY
  chmod 600 "$ISO/account.config" 2>/dev/null || true
  ARGS+=(-username "$STEAM_USERNAME" -remember-password)
else
  ARGS+=(-username "$STEAM_USERNAME")
  if [ -n "${STEAM_PASSWORD:-}" ]; then
    ARGS+=(-password "$STEAM_PASSWORD")
  else
    ARGS+=(-no-mobile)
  fi
fi

echo "Downloading official PEAK DLLs (app $APP_ID, depot $DEPOT_ID) ..."
"$DD" "${ARGS[@]}"

mkdir -p "$LIBS"
for rel in \
  PEAK_Data/Managed/UnityEngine.dll \
  PEAK_Data/Managed/UnityEngine.CoreModule.dll \
  PEAK_Data/Managed/PhotonRealtime.dll \
  PEAK_Data/Managed/Photon3Unity3D.dll; do
  src="$OUT/$rel"
  if [ ! -f "$src" ]; then
    echo "Missing downloaded file: $rel" >&2
    exit 1
  fi
  name="$(basename "$rel")"
  cp -f "$src" "$LIBS/$name"
  size="$(wc -c < "$LIBS/$name" | tr -d ' ')"
  echo "Copied $LIBS/$name ($size bytes)"
done
echo "Done: libs updated"
