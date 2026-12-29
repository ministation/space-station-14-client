#!/usr/bin/env bash
# Builds an Android engine bundle (managed assemblies + engine resources.zip) for one
# engine version. The launcher downloads these bundles per server engine_version,
# mirroring the PC SS14 launcher engine downloads.
#
# Usage: android/scripts/build-engine-bundle.sh [version] [engine_dir]
#   version    manifest key, must match the server /info build.engine_version
#   engine_dir patched RobustToolbox tree; default vendor/RobustToolbox
# Output: android/engine/dist/engine-<version>.zip
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ENGINE_DIR="${2:-${ENGINE_DIR:-$ROOT/vendor/RobustToolbox}}"
ENGINE_DIR="$(cd "$ENGINE_DIR" && pwd)"
if [ -n "${1:-}" ]; then
    VERSION="$1"
else
    VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ENGINE_DIR/MSBuild/Robust.Engine.Version.props" | head -1)"
fi
[ -n "$VERSION" ] || { echo "engine version not found" >&2; exit 1; }

OUT="$ROOT/android/engine/dist"
STAGE="$ROOT/android/engine/stage/$VERSION"
rm -rf "$STAGE"
mkdir -p "$STAGE" "$OUT"
# Keep per-version builds from mixing stale dependency DLLs in the shared output dir.
rm -rf "$ROOT/android/engine/bin" "$ROOT/android/engine/obj"

export ANDROID_HOME="${ANDROID_HOME:-/root/workspaces/default-workspace/android-sdk}"
dotnet build "$ROOT/android/engine/EngineBundle.csproj" \
    -c Release \
    -p:TargetOS=Android \
    -p:UseSystemSqlite=True \
    "-p:EngineDir=$ENGINE_DIR" \
    --nologo -p:UseSharedCompilation=false -nodeReuse:false

BIN="$ROOT/android/engine/bin/Release/net10.0"
[ -f "$BIN/Robust.Client.dll" ] || { echo "engine build output missing: $BIN/Robust.Client.dll" >&2; exit 1; }
if strings "$BIN/Robust.Client.dll" | grep -q SystemFontManagerFontconfig; then
    echo "ERROR: engine built with FREEDESKTOP branch, expected ANDROID" >&2; exit 1
fi

# Managed payload: every assembly the engine needs; native .so files stay in the APK.
# Keep TerraFX.Interop.Windows.dll: Clyde/WindowReg/GLContextAngle have fields of its types
# (HWND etc.), and Mono JIT resolves them even though the Windows branches never run on Android.
find "$BIN" -maxdepth 1 -name '*.dll' ! -name 'EngineBundle.dll' -exec cp -f {} "$STAGE/" \;
(cd "$ENGINE_DIR/Resources" && jar cfM "$STAGE/resources.zip" $(find . -type f | sed 's#^\./##'))

for f in Robust.Shared.dll Robust.Client.dll resources.zip; do
    [ -s "$STAGE/$f" ] || { echo "engine bundle missing $f" >&2; exit 1; }
done

ZIP="$OUT/engine-$VERSION.zip"
rm -f "$ZIP"
(cd "$STAGE" && jar cfM "$ZIP" *.dll resources.zip)
SHA="$(sha256sum "$ZIP" | cut -d' ' -f1)"
SIZE="$(stat -c%s "$ZIP")"
echo "engine bundle: $ZIP"
echo "files: $(ls "$STAGE" | wc -l)"
echo "size: $SIZE"
echo "sha256: $SHA"
echo "manifest entry: \"$VERSION\":{\"url\":\"https://cdn.ministation.ru/android/engine/$VERSION/engine-arm64.zip\",\"sha256\":\"$SHA\",\"size\":$SIZE}"
