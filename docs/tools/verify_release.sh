#!/usr/bin/env bash
# Проверка выпущенного APK: локальная сборка, README, CDN и GitHub должны совпадать.
# Запуск: docs/tools/verify_release.sh [--github] [--published]
#   --github    скачать ассет релиза и сверить хеш
#   --published не смотреть на локальную сборку, сверять README, CDN и GitHub между собой
# Код возврата 0 значит всё сошлось.
set -euo pipefail

cd "$(dirname "$0")/../.."
REPO="ministation/space-station-14-client"
APK="android/host/bin/Release/net10.0-android/space-station.apk"
SIGN_CERT="c5c81ad38d37a3dd772e416cb2132f75b52444bb087e038c631ad5767df58d42"
BT=$(ls -d ${ANDROID_HOME:-/home/dsh/android-sdk}/build-tools/* 2>/dev/null | tail -1 || true)
TMP=$(mktemp -d)
trap 'rm -rf "$TMP"' EXIT

fail=0
check() { # name expected actual
    if [ "$2" = "$3" ]; then echo "ok   $1"; else echo "FAIL $1: ожидалось $2, получено $3"; fail=1; fi
}

if [ "${1:-}" = "--published" ] || [ "${2:-}" = "--published" ]; then
    PUBLISHED=1
else
    PUBLISHED=0
fi

if [ "$PUBLISHED" = 1 ]; then
    VERSION=$(grep -oE 'releases/tag/android-v[0-9.]+' README.md | head -1 | sed 's:.*android-v::')
    LOCAL=$(grep -oE '[a-f0-9]{64}' README.md | head -1)
    echo "проверяю выпущенную версию $VERSION, sha256 из README $LOCAL"
else
    VERSION=$(sed -n 's:.*<ApplicationDisplayVersion>\(.*\)</ApplicationDisplayVersion>.*:\1:p' android/host/Content.Android.csproj)
    CODE=$(sed -n 's:.*<ApplicationVersion>\(.*\)</ApplicationVersion>.*:\1:p' android/host/Content.Android.csproj)
    [ -f "$APK" ] || { echo "нет локальной сборки: $APK"; exit 1; }
    LOCAL=$(sha256sum "$APK" | cut -d' ' -f1)
    echo "версия $VERSION (code $CODE), локальный sha256 $LOCAL"
fi

check "README sha256" "$LOCAL" "$(grep -oE '[a-f0-9]{64}' README.md | head -1)"
check "CDN latest"    "$LOCAL" "$(curl -s --max-time 180 https://cdn.ministation.ru/android/latest/space-station.apk | sha256sum | cut -d' ' -f1)"
check "CDN $VERSION"  "$LOCAL" "$(curl -s --max-time 180 "https://cdn.ministation.ru/android/$VERSION/space-station.apk" | sha256sum | cut -d' ' -f1)"

if [ "$PUBLISHED" = 0 ] && [ -n "$BT" ] && [ -x "$BT/apksigner" ]; then
    check "подпись APK" "$SIGN_CERT" "$("$BT/apksigner" verify --print-certs "$APK" 2>/dev/null | sed -n 's/.*SHA-256 digest: //p' | head -1)"
else
    echo "skip подпись APK: режим --published или нет build-tools"
fi

if [ "${1:-}" = "--github" ] || [ "${2:-}" = "--github" ]; then
    TMPAPK="$TMP/release.apk"
    curl -sL --max-time 600 -o "$TMPAPK" "https://github.com/$REPO/releases/download/android-v$VERSION/space-station.apk"
    check "GitHub asset" "$LOCAL" "$(sha256sum "$TMPAPK" | cut -d' ' -f1)"
fi

# --- Движок: manifest.json и бандлы под версии движка сервера ---
ENGINE_MANIFEST_URL="https://cdn.ministation.ru/android/engine/manifest.json"
MANIFEST_JSON="$(curl -fsS --max-time 60 "$ENGINE_MANIFEST_URL" 2>/dev/null || true)"
if [ -z "$MANIFEST_JSON" ]; then
    echo "FAIL engine manifest: $ENGINE_MANIFEST_URL недоступен"
    fail=1
else
    echo "ok   engine manifest"
    ENGINE_ENTRIES="$(python3 - "$MANIFEST_JSON" <<'PY'
import json, sys
try:
    data = json.loads(sys.argv[1])
except Exception as e:
    print("BAD", e)
    raise SystemExit(0)
engines = data.get("engines") if isinstance(data, dict) else None
if not isinstance(engines, dict) or not engines:
    print("EMPTY")
    raise SystemExit(0)
for ver in sorted(engines, key=lambda s: [int(x) if x.isdigit() else x for x in s.replace("-", ".").split(".")]):
    e = engines[ver] or {}
    print(f"{ver}\t{e.get('sha256','')}\t{e.get('size','')}\t{e.get('url','')}")
PY
    )"
    if [ -z "$ENGINE_ENTRIES" ] || echo "$ENGINE_ENTRIES" | grep -q "^BAD\|^EMPTY"; then
        echo "FAIL engine manifest: пустой или некорректный JSON"
        fail=1
    else
        while IFS=$'\t' read -r ver sha size url; do
            [ -n "$ver" ] || continue
            code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 60 "$url" || true)"
            check "CDN engine $ver HTTP" "200" "$code"
            if [ -f "android/engine/dist/engine-$ver.zip" ]; then
                LZIP="android/engine/dist/engine-$ver.zip"
                check "engine manifest $ver sha256" "$(sha256sum "$LZIP" | cut -d' ' -f1)" "$sha"
                check "engine manifest $ver size" "$(stat -c%s "$LZIP")" "$size"
                check "CDN engine $ver sha256" "$(sha256sum "$LZIP" | cut -d' ' -f1)" "$(curl -fsS --max-time 180 "$url" | sha256sum | cut -d' ' -f1)"
            fi
        done <<<"$ENGINE_ENTRIES"
    fi
fi

if [ "$PUBLISHED" = 0 ]; then
    python3 docs/tools/pad_sim.py > "$TMP/pad.txt" || { echo "FAIL раскладка панели"; tail -3 "$TMP/pad.txt"; fail=1; }
fi
[ "$fail" -eq 0 ] && echo "все проверки прошли" || echo "есть расхождения"
exit "$fail"
