#!/usr/bin/env bash
# Клонирует RobustToolbox v299.3.0 (версия движка Mini Station) в vendor/RobustToolbox,
# применяет Android-патч движка android/patches/robust-android-v299.patch и патч
# сокетов Lidgren android/patches/lidgren-android-v299.patch.
# Скрипт идемпотентен: повторный запуск сбрасывает движок и сабмодули на тег и применяет патчи заново.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ENGINE="${ENGINE_DIR:-$ROOT/vendor/RobustToolbox}"
PATCH="$ROOT/android/patches/robust-android-v299.patch"
LIDGREN_PATCH="$ROOT/android/patches/lidgren-android-v299.patch"
REF="v299.3.0"

[ -f "$PATCH" ] || { echo "patch not found: $PATCH" >&2; exit 1; }
[ -f "$LIDGREN_PATCH" ] || { echo "patch not found: $LIDGREN_PATCH" >&2; exit 1; }

if [ ! -d "$ENGINE/.git" ]; then
    echo "cloning RobustToolbox $REF -> $ENGINE"
    mkdir -p "$(dirname "$ENGINE")"
    git clone --depth 1 --branch "$REF" https://github.com/space-wizards/RobustToolbox.git "$ENGINE"
fi

git -C "$ENGINE" fetch --depth 1 origin "refs/tags/$REF:refs/tags/$REF" 2>/dev/null || true
git -C "$ENGINE" checkout -q -f "$REF"
git -C "$ENGINE" clean -qfd -e bin -e obj
git -C "$ENGINE" submodule update --init --force --depth 1

echo "applying $PATCH"
git -C "$ENGINE" apply --whitespace=nowarn "$PATCH"

# Android-сокеты Lidgren: доступность данных без Poll и IPv4-mapped адреса.
echo "applying $LIDGREN_PATCH"
git -C "$ENGINE/Lidgren.Network/Lidgren.Network" apply --whitespace=nowarn "$LIDGREN_PATCH"

echo "engine ready: $ENGINE"