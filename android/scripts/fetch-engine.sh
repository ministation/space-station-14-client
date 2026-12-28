#!/usr/bin/env bash
# Клонирует RobustToolbox v300.0.0 + фикс ContentStart из форка Mini Station
# (github.com/ministation/RobustToolbox, коммит a047f6d) в vendor/RobustToolbox,
# применяет Android-патч движка android/patches/robust-android-v300.patch и патч
# сокетов Lidgren android/patches/lidgren-android-v299.patch (сабмодуль не менялся).
# Скрипт идемпотентен: повторный запуск сбрасывает движок и сабмодули на коммит и применяет патчи заново.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ENGINE="${ENGINE_DIR:-$ROOT/vendor/RobustToolbox}"
PATCH="$ROOT/android/patches/robust-android-v300.patch"
LIDGREN_PATCH="$ROOT/android/patches/lidgren-android-v299.patch"
ENGINE_REPO="https://github.com/ministation/RobustToolbox.git"
REF="a047f6d11920572cf38c2d8ac140e62bf69f8b64"

[ -f "$PATCH" ] || { echo "patch not found: $PATCH" >&2; exit 1; }
[ -f "$LIDGREN_PATCH" ] || { echo "patch not found: $LIDGREN_PATCH" >&2; exit 1; }

if [ ! -d "$ENGINE/.git" ]; then
    echo "initializing RobustToolbox $REF -> $ENGINE"
    mkdir -p "$ENGINE"
    git -C "$ENGINE" init -q
fi

git -C "$ENGINE" remote set-url origin "$ENGINE_REPO" 2>/dev/null || git -C "$ENGINE" remote add origin "$ENGINE_REPO"
git -C "$ENGINE" fetch --depth 1 origin "$REF"
git -C "$ENGINE" checkout -q -f "$REF"
git -C "$ENGINE" clean -qfd -e bin -e obj
git -C "$ENGINE" submodule update --init --force --depth 1

echo "applying $PATCH"
git -C "$ENGINE" apply --whitespace=nowarn "$PATCH"

# Android-сокеты Lidgren: доступность данных без Poll и IPv4-mapped адреса.
echo "applying $LIDGREN_PATCH"
git -C "$ENGINE/Lidgren.Network/Lidgren.Network" apply --whitespace=nowarn "$LIDGREN_PATCH"

echo "engine ready: $ENGINE"
