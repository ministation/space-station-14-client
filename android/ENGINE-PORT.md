# Android-порт движка: RobustToolbox v299.3.0

Клиент собирается из двух частей: движок RobustToolbox и приложение (`android/host`).

- База: upstream space-wizards/RobustToolbox, тег `v299.3.0` (коммит e8d102e). Сервер Mini Station
  работает на том же теге, поэтому формат пакетов и протокол совпадают.
- Поверх тега применяются `android/patches/robust-android-v299.patch` (Android-хост, SDL3, EGL/GLES-рендер,
  тач-управление, PathOffset, монтирование ресурсов из zip, мобильный лайтмап) и
  `android/patches/lidgren-android-v299.patch` (сокеты Lidgren на Android: опрос без `Poll` и IPv4-mapped адреса).
- Патч движка перенесён с mobile-порта SolomonNumb1 (`android/299.1.1`, коммит b8976c4) и сохраняет
  Mini-доработки: мобильный CPU-лайтмап, кадровые бюджеты PVS и света, тач-ввод, отладочные логи.
- Готовый движок лежит в `vendor/RobustToolbox` (в git не коммитится), его ставит
  `android/scripts/fetch-engine.sh`: клон тега, сабмодули, оба патча. Скрипт идемпотентен.

## Что вошло из Android-порта 299.1.1

При обновлении движка 295.0.2 -> 299.3.0 в патч вошли Android-правки эталонного mobile-порта для 299,
без которых на телефонах были бы проблемы с загрузкой контента и GLES:

- `CompIdx` на Android не использует generic-статику `Store<T>.Index` (индекс по словарю типов),
  плотные компоненты (`dense`) на Android отключены, `EntityEventBus.Directed` берёт `registration.Idx`.
- `SerializationManager`: на Android выражения компилируются интерпретатором
  (`Compile(preferInterpretation: true)`), регистрация data definition идёт последовательно или с
  `MaxDegreeOfParallelism = 2`, рефлексия не валит загрузку на неподдерживаемых типах.
- Clyde: проверка float/half-float FBO на GLES (RG32F/R11FG11FB10F/Rgba16F только после probe
  `GL_EXT_color_buffer_float` и `GL_OES_texture_float_linear`), fallback на Rgba8 при неполном FBO,
  проверка sRGB по фактическому encoding окна, `display.ogl_block_float_framebuffers`.
- `ModLoader`: контекст загрузки контента делегирует сборки движка в ALC движка.
- `HappyEyeballsHttp`/`HttpClientHolder`: DNS и NAT64 на Android, опциональный внешний HTTP-обработчик.
- `GameController.RobustModules`: на Android пропускается необязательный WebView.
- Lidgren: `NetPeer.Internal.cs` на Android проверяет `Available` вместо `Poll`, `Ipv4MappedToIPv6`
  нормализуется при поиске соединения и handshake.
- `EntityEvents`/`EntityEventBus`: события с `ICancellableEvent`; старые `Handled`/`Cancellable`
  помечены obsolete, как в upstream 299.
- `ResourceCache.Preload`: общий список `/Textures/` на оба прохода, CVar-ы preload сохранены.
- `PrototypeManager`: `UpdateCategories()` остаётся внутри `try` после `InstantiateKinds`.
- `TypeHelpers`: `Attribute.IsDefined` в try/catch на `TypeLoadException`.

## Сабмодули

Сабмодули стоят на коммитах, которые требует v299.3.0:

| сабмодуль | коммит |
|---|---|
| Lidgren.Network/Lidgren.Network | 5c62ba0f |
| Robust.LoaderApi | 2b6a7db8 |
| XamlX | 8d9b5a8c |
| cefglue | f8f5135d |

Патч `lidgren-android-v299.patch` применяется к Lidgren 5c62ba0f: это только Android-правки сокетов,
протоколы MTU/fragmentation не меняются.

## Обязательный TargetOS=Android

`MSBuild/Robust.Platform.props` при пустом `TargetOS` подставляет ОС хоста, то есть Linux, даже
если приложение собрано как `net10.0-android`. Глобальное свойство `TargetOS` из app-проекта в
проекты движка не пробрасывается, поэтому его нужно передавать явно:

```bash
dotnet build android/host/Content.Android.csproj -f net10.0-android -c Release -p:TargetOS=Android
```

- Без параметра: `DefineConstants = ...;LINUX;UNIX;FREEDESKTOP`, движок подключает fontconfig и
  desktop-ветки. На Android это DllNotFoundException на libfontconfig в рантайме.
- С `-p:TargetOS=Android`: `DefineConstants = ...;LINUX;UNIX;ANDROID`, ветки Android включены,
  fontconfig не подключается.

`android/scripts/build-apk.sh` передаёт параметр и после сборки проверяет, что в
`Robust.Client.dll` нет символов `SystemFontManagerFontconfig` (то есть FREEDESKTOP-ветка не уехала
в APK).

## Ресурсы движка

`android/host/engine-resources.zip` собирается из `vendor/RobustToolbox/Resources` (корень архива без
префикса `Resources/`). После обновления движка его нужно пересобрать:

```bash
(cd vendor/RobustToolbox/Resources && jar cfM ../../../android/host/engine-resources.zip $(find . -type f | sed 's#^\./##'))
```

На устройстве архив распаковывается в `files/resources.zip` при смене версии приложения, поэтому
при обновлении движка поднимайте `ApplicationVersion` в `android/host/Content.Android.csproj`.

## Нативные библиотеки

SDL3 (f0e99e7c), FreeType (VER-2-13-3), OpenAL Soft (1.24.3), zstd (v1.5.7), libsodium (1.0.20),
сборка под arm64-v8a и x86_64: `android/scripts/build-native-libs.sh <abi>`, результат в
`android/native/<abi>`, оттуда `build-apk.sh` копирует их в `android/host/lib/<abi>` для упаковки в APK.
Версии нативных зависимостей между движками 295 и 299 не менялись, готовые `.so` переиспользуются.
NDK для сборки APK не нужен, только для `build-native-libs.sh`.