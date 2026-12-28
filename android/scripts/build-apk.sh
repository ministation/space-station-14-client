#!/usr/bin/env bash
# Собирает APK Android-лаунчера Mini Station. Движок в APK не входит: лаунчер
# скачивает Android-бандл под версию движка сервера из android/engine/manifest.json
# (см. android/scripts/build-engine-bundle.sh и upload-engine.sh).
#
# Требования: .NET 10 SDK + workload android, Android SDK (platform 36, build-tools 36),
# JDK 21, собранные нативные библиотеки (android/scripts/build-native-libs.sh для arm64-v8a и x86_64).
#
# Usage: android/scripts/build-apk.sh [Debug|Release]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
CONFIG="${1:-Release}"
PROJECT="$ROOT/android/host/Content.Android.csproj"

export ANDROID_HOME="${ANDROID_HOME:-$HOME/android-sdk}"
export JAVA_HOME="${JAVA_HOME:-/usr/lib/jvm/java-21-openjdk-amd64}"

for abi in arm64-v8a x86_64; do
    [ -d "$ROOT/android/native/$abi" ] || {
        echo "native libs missing for $abi: run android/scripts/build-native-libs.sh $abi" >&2
        exit 1
    }
    # csproj берёт нативы из android/host/lib/<abi>, это промежуточная папка сборки.
    mkdir -p "$ROOT/android/host/lib/$abi"
    cp -f "$ROOT/android/native/$abi"/*.so "$ROOT/android/host/lib/$abi/"
done

dotnet build "$PROJECT" \
    -c "$CONFIG" \
    -f net10.0-android \
    -p:TargetOS=Android \
    -p:AndroidSdkDirectory="$ANDROID_HOME" \
    -p:JavaSdkDirectory="$JAVA_HOME"

APK=$(ls -t "$ROOT/android/host/bin/$CONFIG/net10.0-android/"*-Signed.apk 2>/dev/null | head -n 1)
[ -n "$APK" ] || { echo "APK not found" >&2; exit 1; }
# Re-sign with v1 + v2 + v3: some sideload installers refuse APKs that only
# carry the v2/v3 signature and report a missing certificate.
ANDROID_HOME="$ANDROID_HOME" bash "$ROOT/android/scripts/sign-apk.sh" "$APK"

# Release artifact name. The package id stays ru.ministation.client so the
# installed app updates over the old one; only the file the player downloads
# is called space-station.apk.
OUT="$(dirname "$APK")/space-station.apk"
[ "$APK" = "$OUT" ] || mv -f "$APK" "$OUT"
APK="$OUT"

# Движок теперь качается под версию сервера, поэтому его сборок в APK быть не должно.
APK_CONTENTS="$(unzip -l "$APK")"
if grep -qE "lib_(Robust\.Client|Robust\.Shared)\.dll\.so|Robust\.Client\.dll" <<<"$APK_CONTENTS"; then
    echo "ERROR: engine assemblies must not be bundled in the APK" >&2
    exit 1
fi
# APK collects the android-arm64 ABI (RuntimeIdentifiers=android-arm64), as before.
for so in libSDL3.so libopenal.so libsodium.so libzstd.so; do
    grep -q "lib/arm64-v8a/$so" <<<"$APK_CONTENTS" || { echo "ERROR: APK missing lib/arm64-v8a/$so" >&2; exit 1; }
done

echo "APK: $APK ($(du -h "$APK" | cut -f1))"
