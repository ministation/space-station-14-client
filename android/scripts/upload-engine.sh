#!/usr/bin/env bash
# Builds manifest.json from android/engine/dist/engine-*.zip and uploads the
# per-version Android engine bundles + manifest to cdn.ministation.ru.
# Engine versions are the keys the launcher looks up from server /info build.engine_version.
# Env overrides: CDN_HOST, CDN_PORT, CDN_USER, CDN_PATH, SSH_KEY
set -euo pipefail

cd "$(dirname "$0")/../.."
DIST="android/engine/dist"
CDN_HOST="${CDN_HOST:-91.214.69.111}"
CDN_PORT="${CDN_PORT:-2210}"
CDN_USER="${CDN_USER:-root}"
CDN_PATH="${CDN_PATH:-/var/www}"
SSH_KEY="${SSH_KEY:-$HOME/.ssh/tunnel_ed25519}"
SSH_OPTS=(-o ProxyJump=none -o StrictHostKeyChecking=accept-new)
[ -f "$SSH_KEY" ] && SSH_OPTS+=(-i "$SSH_KEY")

[ -d "$DIST" ] || { echo "missing $DIST: run android/scripts/build-engine-bundle.sh first" >&2; exit 1; }
ZIPS=($(ls "$DIST"/engine-*.zip 2>/dev/null | sort -V))
[ "${#ZIPS[@]}" -gt 0 ] || { echo "no engine bundles in $DIST" >&2; exit 1; }

MANIFEST="$DIST/manifest.json"
{
    echo '{"engines":{'
    first=1
    for z in "${ZIPS[@]}"; do
        ver="$(basename "$z" .zip)"; ver="${ver#engine-}"
        sha="$(sha256sum "$z" | cut -d' ' -f1)"
        size="$(stat -c%s "$z")"
        [ "$first" = 1 ] || echo ","
        printf '  "%s": {"url": "https://cdn.ministation.ru/android/engine/%s/engine-arm64.zip", "sha256": "%s", "size": %s}' "$ver" "$ver" "$sha" "$size"
        first=0
        echo
    done
    echo '}}'
} > "$MANIFEST"

echo "Uploading ${#ZIPS[@]} engine bundle(s) and manifest to $CDN_USER@$CDN_HOST:$CDN_PATH/android/engine"
ssh "${SSH_OPTS[@]}" -p "$CDN_PORT" "$CDN_USER@$CDN_HOST" "mkdir -p '$CDN_PATH/android/engine'"
for z in "${ZIPS[@]}"; do
    ver="$(basename "$z" .zip)"; ver="${ver#engine-}"
    remote="$CDN_PATH/android/engine/$ver"
    ssh "${SSH_OPTS[@]}" -p "$CDN_PORT" "$CDN_USER@$CDN_HOST" "mkdir -p '$remote'"
    scp "${SSH_OPTS[@]}" -P "$CDN_PORT" "$z" "$CDN_USER@$CDN_HOST:$remote/engine-arm64.zip"
    ssh "${SSH_OPTS[@]}" -p "$CDN_PORT" "$CDN_USER@$CDN_HOST" "chmod 644 '$remote/engine-arm64.zip'"
done
scp "${SSH_OPTS[@]}" -P "$CDN_PORT" "$MANIFEST" "$CDN_USER@$CDN_HOST:$CDN_PATH/android/engine/manifest.json"
ssh "${SSH_OPTS[@]}" -p "$CDN_PORT" "$CDN_USER@$CDN_HOST" "chmod 644 '$CDN_PATH/android/engine/manifest.json'"

curl -fsS "https://cdn.ministation.ru/android/engine/manifest.json" > /tmp/engine-manifest-published.json
for z in "${ZIPS[@]}"; do
    ver="$(basename "$z" .zip)"; ver="${ver#engine-}"
    local_sha="$(sha256sum "$z" | cut -d' ' -f1)"
    remote_sha="$(curl -fsS "https://cdn.ministation.ru/android/engine/$ver/engine-arm64.zip" | sha256sum | cut -d' ' -f1)"
    if [ "$local_sha" != "$remote_sha" ]; then
        echo "FAIL engine $ver: CDN sha $remote_sha != local $local_sha" >&2
        exit 1
    fi
    echo "ok   engine $ver: https://cdn.ministation.ru/android/engine/$ver/engine-arm64.zip ($local_sha)"
done
echo "ok   manifest: https://cdn.ministation.ru/android/engine/manifest.json"
echo "OK"
