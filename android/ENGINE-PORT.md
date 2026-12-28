# Android-порт движка: RobustToolbox v300.0.0

Клиент собирается из двух частей: движок RobustToolbox и приложение (`android/host`). Движок
больше не входит в APK: приложение собирается отдельно, а движок ставится лаунчером как бандл
под версию сервера (см. `android/README.md`).

- База: форк Mini Station `github.com/ministation/RobustToolbox`, коммит `a047f6d119` (`rt/300-contentstart-sandbox`),
  то есть upstream-тег `v300.0.0` (a97a4da) плюс фикс загрузки контента при ContentStart (a047f6d).
  Сервер Mini Station работает на этом же коммите, поэтому формат пакетов и протокол совпадают.
- Поверх базы применяются `android/patches/robust-android-v300.patch` (Android-хост, SDL3, EGL/GLES-рендер,
  тач-управление, PathOffset, монтирование ресурсов из zip, мобильный лайтмап, фикс стен) и
  `android/patches/lidgren-android-v299.patch` (сокеты Lidgren: опрос без `Poll` и IPv4-mapped адреса;
  сабмодуль Lidgren в 300 не менялся, патч тот же).
- Для движка 299.3.0 остаётся `android/patches/robust-android-v299.patch` (135 файлов); из него собирается
  бандл 299.3.0 для серверов на старом движке.
- Готовые деревья: `vendor/RobustToolbox` (300.0.0 + патч) ставит `android/scripts/fetch-engine.sh`;
  чистое пропатченное 299.3.0 дерево для бандла можно получить тегом v299.3.0 и v299-патчем.

## Что вошло из Android-порта и Mini-доработок

- Android-хост движка: `PathOffset`, загрузка content-сборок из `/Assemblies`, `resources.zip` из `PathOffset`,
  `GameController.Start(args, options, contentStart, null)`, хуки ввода/IME и мобильные cvar-ы.
- SDL3-окно и EGL/GLES-рендер, проверка float/half-float FBO на GLES, fallback на RGBA8, проверка sRGB
  по фактическому encoding окна, `display.ogl_block_float_framebuffers`.
- Мобильный CPU-лайтмап (`Clyde.MobileLighting.cs`, `mobile-lightmap.swsl`): сетка 1 мировая единица,
  окклюдеры в клетки, заливка источников BFS, wall bleed 0.55, маска стен в alpha, линейный цвет света.
  CPU-ядро между маркерами `mobile-lightmap-cpu-core` проверяет `tools/LightmapBench` (11 проверок).
- Фикс стен: квад лайтмапа рисуется при выключенном stencil-тесте (`IsStencilling = false` на время
  `_drawQuad`), поэтому wall bleed попадает на клетки стен. Раньше lighting-FOV помечал клетки стен
  как окклюдированные (stencil 0), стены оставались видимыми (финальный FOV), но без света. Скрытые
  за стенами клетки по-прежнему закрывает финальный `ApplyFovToBuffer`.
- Тач-управление: `MobileControlsOverlay`, `VirtualThumbstick`, `PojavActionButton`, путь касаний в
  `GameController.Input` и `UserInterfaceManager.Input`, долгое нажатие, прокрутка, мультитач.
- Сериализация на Android: `CompIdx` без generic-статики, интерпретация serialization-выражений,
  `ModLoader` с контекстом загрузки контента, `HappyEyeballsHttp`/DNS/NAT64, `AssemblyTypeChecker`.
- Lidgren: доступность данных без `Poll`, нормализация IPv4-mapped адресов.
- Фикс форка `a047f6d`: при ContentStart (`_useLoadContext=false`) контент грузится с диска даже при
  включённом sandboxing, иначе в default ALC появлялись две копии сборок с разной идентичностью типов.

## Что изменилось при переходе 299.3.0 -> 300.0.0

В v300.0.0 upstream изменил цвета и освещение (sRGB/LinearColor): `GetClearColorEvent.Color` и
`MapLightComponent.AmbientLightColor` стали sRGB, буфер света очищается через `.ToLinear()`,
`LightLevelSystem` считает в `LinearColor`, `DrawPrimitives`/`DrawCircle` больше не конвертируют sRGB
дважды. Android-лайтмап уже переводит цвет источников через `Color.FromSrgb` в линейное пространство,
поэтому CPU-ядро и `mobile-lightmap.swsl` не менялись; `LightmapBench` проходит бит в бит (11/11).
Также в v300 вошли фикс `shadow-depth` (clamp глубины у краёв), `DebugGroup`-и и warmup NetSerializer;
конфликты патча (4 файла) сведены так, чтобы сохранить и upstream-правки, и Android-поведение.
Подробности в `docs/android-status.md`, раздел 1.2.0.

## Сабмодули

| сабмодуль | коммит |
|---|---|
| Lidgren.Network/Lidgren.Network | 5c62ba0f |
| Robust.LoaderApi | 2b6a7db8 |
| XamlX | 8d9b5a8c |
| cefglue | f8f5135d |

## Обязательный TargetOS=Android

`MSBuild/Robust.Platform.props` при пустом `TargetOS` подставляет ОС хоста, то есть Linux, даже если
проект собирается как Android. Глобальное свойство `TargetOS` из app-проекта в проекты движка не
пробрасывается, поэтому его нужно передавать явно. `build-engine-bundle.sh` и `EngineBundle.csproj`
передают `-p:TargetOS=Android`; без него движок подключает fontconfig и desktop-ветки и падает на
Android с `DllNotFoundException: libfontconfig`.

## Ресурсы движка

`resources.zip` собирается из `Resources/` пропатченного движка и кладётся в корень бандла движка
(`android/scripts/build-engine-bundle.sh`). При установке движка `MainActivity` копирует его в
`FilesDir/resources.zip`; старая встроенная копия `android/host/engine-resources.zip` из APK удалена.
При обновлении движка ресурсы обновляются вместе с бандлом, поднимать версию приложения для этого не нужно.

## Нативные библиотеки

SDL3 (f0e99e7c), FreeType (VER-2-13-3), OpenAL Soft (1.24.3), zstd (v1.5.7), libsodium (1.0.20) собираются
под arm64-v8a и x86_64: `android/scripts/build-native-libs.sh <abi>`, результат в `android/native/<abi>`,
оттуда `build-apk.sh` копирует их в `android/host/lib/<abi>` для упаковки в APK. Версии нативных
зависимостей между движками 295, 299 и 300 не менялись, готовые `.so` переиспользуются. Нативные
библиотеки остаются в APK и переживают смену бандла движка.
