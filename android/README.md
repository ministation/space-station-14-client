# Android-клиент Space Station 14

Здесь лежит Android-приложение, которое запускает **настоящий клиент Space Station 14**.
Движок RobustToolbox 300.0.0 и контент сервера скачиваются с CDN: в APK лежит только лаунчер,
нативные библиотеки и загрузчик движка. Лаунчер берёт версию движка из `/info` сервера и ставит
Android-бандл этой версии (как официальный лаунчер SS14 на ПК), поэтому смена движка на сервере
больше не требует пересборки APK: нужен только новый бандл в `android/engine/manifest.json`.

```
android/host/                    Android-проект (net10.0-android): лаунчер + загрузчик движка
android/engine/                  сборка бандлов движка (EngineBundle.csproj, dist/, manifest.json)
android/patches/                 Android-патч RobustToolbox 300.0.0, v299.3.0 для старого движка и патч Lidgren
android/scripts/fetch-engine.sh  клон движка (форк Mini Station a047f6d) + патчи в vendor/RobustToolbox
android/scripts/build-engine-bundle.sh  бандл движка для manifest.json
android/scripts/build-native-libs.sh    SDL3, FreeType, OpenAL, zstd, libsodium под Android
android/scripts/build-apk.sh     сборка APK лаунчера
android/scripts/upload-engine.sh заливка бандлов движков и manifest.json на CDN
android/scripts/upload-cdn.sh    заливка APK на CDN
android/native/<abi>/*.so        результат build-native-libs.sh (gitignore)
```

## Как это работает

1. APK содержит лаунчер, нативные библиотеки SDL3, FreeType, OpenAL, zstd, libsodium и загрузчик
   движка. Сборок Robust.Shared/Robust.Client в APK нет.
2. Лаунчер получает у сервера `/info`: билд (`build.version`), версию движка (`build.engine_version`),
   манифест контента и адреса загрузки.
3. Под `build.engine_version` лаунчер читает `https://cdn.ministation.ru/android/engine/manifest.json`,
   качает бандл, сверяет SHA-256 и распаковывает его в `no_backup/engines/<версия>/`. В бандле лежат
   `Robust.Shared.dll`, `Robust.Client.dll`, их managed-зависимости и `resources.zip` (шейдеры и
   локали движка). Установленная версия кешируется, манифест запрашивается только при её отсутствии.
4. Если сервер сообщил версию движка, которой нет в манифесте, лаунчер показывает ошибку
   "Server engine <версия> is not available for Android yet. Update the launcher and try again."
   и не начинает качать контент.
5. Контент лежит в `no_backup/content_cache/content_<сервер>/` рядом с манифестом. При смене билда
   сравниваются BLAKE2B-хеши файлов, недостающие качаются потоком `POST /download` с заголовком
   `X-Robust-Download-Protocol: 1` (zstd), старые zip-кеши распаковываются один раз и переиспользуются.
6. `MainActivity` получает `engine_dir` и `engine_version`, подключает резолверы сборок из папки движка
   (`AssemblyLoadContext.Default.Resolving`), загружает `Robust.Shared.dll` и `Robust.Client.dll` из
   `engine_dir` и копирует `engine_dir/resources.zip` в `FilesDir/resources.zip`. Игра запускается с
   `--mount-dir` на папку контента. Вход через auth.spacestation14.com обязателен, гостевой режим убран.

## Бандл движка и манифест

`android/scripts/build-engine-bundle.sh [версия] [путь_к_движку]` собирает бандл из пропатченного
`vendor/RobustToolbox` (или из указанного дерева, например `/tmp/rt299-fixed` для 299.3.0):

- `EngineBundle.csproj` собирает ссылки на `Robust.Client` и `Robust.Shared` с `TargetOS=Android` и
  `UseSystemSqlite=True`, чтобы в выход попали все managed-зависимости;
- в архив попадают все `*.dll`, кроме служебного `EngineBundle.dll`, плюс `resources.zip` из `Resources/` движка.
  `TerraFX.Interop.Windows.dll` оставлен специально: поля `Clyde` и `GLContextAngle` имеют типы из него (`HWND`),
  и Mono на Android загружает их при JIT, даже если ветка Windows никогда не исполняется (без этого DLL игра
  падала на старте с `TypeLoadException: Could not load type of field Clyde+GLContextAngle:_factory`);
- в zip только managed-сборки и ресурсы; нативные `.so` остаются в APK;
- `android/scripts/upload-engine.sh` формирует `android/engine/dist/manifest.json` (`{"engines":{"300.0.0":{"url","sha256","size"}}}`) и заливает бандлы в `/var/www/android/engine/<версия>/engine-arm64.zip`.

Сейчас в манифесте 300.0.0 (текущий сервер) и 299.3.0 (серверы на прежнем движке).

## Сборка

Нужны: .NET 10 SDK с workload android, Android SDK (platform 36, build-tools 36), JDK 21,
Android NDK 27.2.12479018 (для нативных библиотек; готовые `.so` уже лежат в `android/native`).

```bash
android/scripts/fetch-engine.sh                 # движок 300.0.0 + Android-патч в vendor/RobustToolbox
android/scripts/build-native-libs.sh arm64-v8a
android/scripts/build-native-libs.sh x86_64    # можно не пересобирать, если android/native уже есть
android/scripts/build-engine-bundle.sh 300.0.0  # бандл движка в android/engine/dist/
android/scripts/build-apk.sh Release            # APK лаунчера без движка
android/scripts/upload-engine.sh                # бандлы движков и manifest.json на CDN
android/scripts/upload-cdn.sh                   # APK на CDN (android/<версия> и android/latest)
```

APK: `android/host/bin/Release/net10.0-android/space-station.apk` (arm64-v8a, около 34 МБ).
Бандл движка: `android/engine/dist/engine-<версия>.zip` (около 6.6 МБ).

Важно: `-p:TargetOS=Android` обязателен при сборке движка. Без него движок собирается с
desktop-ветками (FREEDESKTOP, fontconfig) и на Android ведёт себя неправильно. `build-engine-bundle.sh`
передаёт параметр сам и проверяет, что в `Robust.Client.dll` нет `SystemFontManagerFontconfig`.

Установка на устройство:

```bash
adb install -r android/host/bin/Release/net10.0-android/space-station.apk
adb shell am start -n ru.ministation.client/crc640001e7ab1265b90d.LauncherActivity
```

## Что проверено

| Что | Статус |
|---|---|
| Сборка движка 300.0.0 под Android (TargetOS=Android) | работает, 0 ошибок |
| Сборка бандлов движка 300.0.0 и 299.3.0 и загрузка на CDN | работает, sha256 на CDN совпадает с локальным |
| Сборка APK 1.3.0 без движка (34 МБ, подпись v1/v2/v3) | работает, 0 ошибок |
| Загрузка контента по манифесту и дельта-обновления | работает, при смене билда качаются только изменения |
| Движок 300.0.0 под Linux/Xvfb: контент, лайтмап, вход на сервер до Gameplay | работает (с тестовой правкой ES sRGB под Xvfb) |
| Загрузка движка лаунчером и его подмена на устройстве | проверена на эмуляторе Android 13 (x86_64): скачивание с CDN, сверка SHA-256, замена пакета при смене SHA-256 в манифесте и загрузка из `MainActivity` |
| Звук (OpenAL Soft) | инициализируется, на устройстве не слушали |

## Ограничения

- Приложению нужно примерно 3 ГБ ОЗУ: движок плюс смонтированный контент. На телефоне с 6-8 ГБ
  это нормально, на слабом эмуляторе андроидный lowmemorykiller убивает процесс.
- Первый запуск требует интернета: ни контент, ни движок в APK не входят. Вход в аккаунт SS14 обязателен.
- Нативные библиотеки остаются в APK. Если будущей версии движка понадобятся новые `.so`, понадобится
  обновление APK; смена только managed-сборок закрывается новым бандлом в manifest.json.
- Загруженный движок нельзя заменить внутри того же процесса Android: смена версии движка требует
  перезапуска приложения (лаунчер и так запускает игру в отдельной Activity, а выход из игры завершает процесс).
- Эмулятор на хосте не поднимается, поэтому реальное устройство и загрузка бандла на нём не проверялись.
- Hub-лаунчер из probes/Probe.AndroidHost больше не нужен: выбор серверов и аккаунт есть в приложении.
