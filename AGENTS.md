# ZOC — памятка для AI-агента

Этот файл читается в начале сессии. Полное руководство по установщику:
[`docs/INSTALLER.md`](docs/INSTALLER.md). Отвечай пользователю по-русски.

## Если просят пересобрать exe / установщик

Рабочая папка — корень проекта (там, где лежат `Zoc.slnx`, `build-installer.ps1`,
`src\`, `installer\`). Все команды — PowerShell.

1. Проверь окружение:

   ```powershell
   dotnet --version
   Test-Path "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
   ```

   Нужен .NET 10 SDK и Inno Setup 6. Если `ISCC.exe` не найден:

   ```powershell
   winget install --id JRSoftware.InnoSetup -e --silent --accept-package-agreements --accept-source-agreements
   ```

2. Собери всё одной командой:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\build-installer.ps1 -Full
   ```

   Именно `-Full`: это релизная self-contained сборка. Не заменяй её обычным
   `dotnet build`: при обычной сборке WPF-оболочка получается без встроенного
   Inno-установщика и при установке пишет «Встроенный установщик не найден».

3. Убедись, что скрипт завершился с кодом `0`. Проверь результаты:

   - `publish\ZOC-Setup.exe` — новый WPF-установщик (self-contained single-file,
     внутрь встроен `artifacts\inner\ZOC-Setup-inner.exe`);
   - `publish\ZOC.exe` — портативный framework-dependent exe;
   - `publish\SHA256SUMS.txt` — контрольные суммы;
   - `dist\ZOC\ZOC.exe` — self-contained приложение для встроенного установщика.

4. В ответе укажи пути, размеры, `FileVersion`/`ProductVersion`, время сборки
   и суммы из `publish\SHA256SUMS.txt`. Для публикации релиза нужны все три
   файла из `publish`: `ZOC.exe`, `ZOC-Setup.exe`, `SHA256SUMS.txt`.

## Что нельзя ломать

- **Тихий режим автообновления.** `AppUpdateService.ApplyAndRestart` запускает
  `ZOC-Setup.exe` с `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` и ждёт код возврата.
  Оболочка обязана в этом режиме не показывать окно, передавать аргументы
  встроенному установщику и возвращать его код выхода (`SilentInstaller.cs`).
- **`AppId` и `[UninstallRun]`** в `installer\ZocSetup.iss` — иначе сломаются
  обновление поверх старой версии и удаление.
- **Задачу `desktopicon`** и ярлыки в меню «Пуск» — оболочка управляет ими через
  `/MERGETASKS="desktopicon"` / `/MERGETASKS="!desktopicon"`.
- **Отдельный тестовый AppId** в ветке `#ifdef TestInstall` — он нужен, чтобы
  тестовая установка не затрагивала реальный ZOC.
- **Автозакрытие запущенного ZOC.** Внутренний установщик
  (`installer\ZocSetup.iss`, `KillRunningZoc` в `InitializeSetup` и
  `PrepareToInstall`) сам завершает `ZOC.exe` через `taskkill /F /IM ZOC.exe`
  (без `/T`, чтобы не задеть процесс автообновления) и ждёт освобождения mutex
  `Local\ZOC.CSharp.SingleInstance`. Не возвращай директиву `AppMutex` без
  альтернативы: иначе Inno падает с ошибкой «Обнаружен запущенный экземпляр ZOC»
  ещё до автозакрытия. WPF-оболочка при запущенном ZOC только показывает в
  прогрессе, что программа будет закрыта автоматически.
- **Внешний вид и навигацию** оболочки без причины не переписывай: тёмная тема,
  акцент `#CDB9FF`, шрифт Google Sans, фон `ContourBackground`, экраны
  Welcome → Options → Progress → Finish + экран ошибки.

## Где менять версию

При выпуске новой версии синхронно обнови:

1. `src\Zoc.App\Zoc.App.csproj` — `<Version>`;
2. `src\Zoc.Installer\Zoc.Installer.csproj` — `<Version>`;
3. `installer\ZocSetup.iss` — `#define MyAppVersion`.

Версия на экране приветствия и в метаданных exe берётся из сборки. После этого
пересобери через `build-installer.ps1 -Full`.

## Безопасное тестирование

Не запускай релизный `publish\ZOC-Setup.exe` «по-настоящему» поверх уже
установленного ZOC пользователя (на исходной машине это `C:\ZOC`): оболочка
по умолчанию подставит прошлую папку из реестра. Для проверок используй
тестовую сборку с `/DTestInstall=1` и переменной
`ZOC_SETUP_TEST_NO_ELEVATE=1` — пошаговая инструкция в
[`docs/INSTALLER.md`](docs/INSTALLER.md), раздел «Тестирование».

## Карта установщика

- `src\Zoc.Installer\MainWindow.xaml` — палитра, стили, четыре экрана и окно.
- `src\Zoc.Installer\MainWindow.xaml.cs` — логика экранов, валидация пути,
  запуск встроенного установщика с `Verb=runas`, прогресс, экран ошибки, финиш.
- `src\Zoc.Installer\InstallerPayload.cs` — встроенный ресурс
  `ZOC-Setup-inner.exe`, извлечение во временную папку, кавычки для аргументов.
- `src\Zoc.Installer\SilentInstaller.cs` — тихий режим для автообновления.
- `src\Zoc.Installer\InnerSetupRunner.cs` — запуск с повышением прав.
- `src\Zoc.Installer\Controls\ContourBackground.cs` — анимированный фон.
- `src\Zoc.Installer\Zoc.Installer.csproj` — WPF-проект; свойства
  `InnerSetupPath` и `InnerPayloadBytes` передаются из `build-installer.ps1`.
- `installer\ZocSetup.iss` — внутренний установщик Inno Setup (файлы, ярлыки,
  деинсталлятор, тихие ключи, `SelfContained`, `TestInstall`).
- `build-installer.ps1` — единая релизная сборка; `hash-publish.ps1` — хеши.
- `Zoc.slnx` — решение, включает `src\Zoc.Installer`.

## Фон приложения и прозрачность разделов

- Настройки в `AppSettings`: `ui_transparency` (0–75), `app_bg_mode`
  (`plain` / `static` / `animated` / `custom`), `app_bg_template`,
  `app_bg_color_source` (`theme` / `track`), `app_bg_dim` (0–80),
  `app_bg_custom_path`, `app_bg_custom_files`. Нормализация —
  `SettingsStore.Load`. Пользовательские файлы копируются в
  `AppPaths.BackgroundsDir` (`data\backgrounds`), исходные имена сохраняются.
- `ThemeService.ApplyInterfaceTransparency` делает кисти поверхностей
  (`CardBrush`, `SidebarBrush`, `HeaderBgBrush`, `SoftBrush`, `TileBrush`,
  `InputBgBrush`, `BtnBrush`, `GhostHoverBrush`, `LogBgBrush`,
  `LogButtonBrush`, `LogButtonHoverBrush`, `AccentSoftBrush`) полупрозрачными
  через root-ресурсы; при смене темы пересчитывается заново.
- `Controls\AppBackgroundView` рисует фон: тема, 4 анимированных шаблона
  (`aurora`, `particles`, `flow`, `orbit`), 4 статичных (`glow`, `waves`,
  `contours`, `shards`), пользовательские изображения (PNG/JPG/GIF через WPF,
  WEBP через SkiaSharp). Подключён в `MainWindow.xaml` перед `RootBorder`
  (`RootBorder` теперь с прозрачным фоном). Кисти и цвета шаблонов приходят
  привязками от `SettingsPage.Background*`.
- `Services\GpuBackgroundRenderer.cs` — GPU-рендер анимированных обоев:
  SharpDX (D3D11 + общая D3D9Ex-текстура + `D3DImage`), полноэкранный
  HLSL-шейдер с теми же 4 шаблонами, плавная смена палитры за 0.85 с.
  Фоновый планировщик будит UI-диспетчер ровно на 24 FPS (`MaxTargetDimension = 800`
  по длинной стороне, апскейл средствами WPF). Включается `AllowGpu="True"`
  только у `AppBackgroundHost` в `MainWindow.xaml`; превью в галерее и
  `ReduceAnimations` (одиночный кадр) используют WPF-сцены или стоп-кадр.
  При ошибке GPU рендерер поднимает `Failed`, и `AppBackgroundView`
  переключается на WPF-fallback (без временных логов).
- `Controls\AppBackgroundView.Scenes.cs` — WPF-сцены превью/fallback.
  Они запекают цвета в замороженные `DrawingImage` и пересобираются при смене
  палитры (`ApplySceneColors`). Нельзя переиспользовать общие кисти
  (`_outlineBrushes` и т. п.) внутри замораживаемых `DrawingImage`: `Freeze()`
  заморозит и их, а `ApplyShownColors` упадёт на изменении цвета.
- `MainWindow.xaml.cs` оборачивает внутренний `Grid` под `RootBorder` в
  `BitmapCache` (`RenderAtScale` = масштаб интерфейса) только когда активен
  GPU-фон и нет прокрутки/переходов/воспроизведения; кэш автоматически
  снимается на время анимаций и возвращается после «тишины», чтобы WPF не
  перерастеризовывал всё окно на каждом кадре.
- `Services\AppBackgroundTemplates.cs` — списки шаблонов и `AppBackgroundPalette`
  (цвета из акцента темы или палитры обложки трека).
- `Services\AppBackgroundImageLoader.cs` — загрузка и валидация изображений,
  кадры GIF, декодирование WEBP (`SkiaSharp`, нативный `libSkiaSharp.dll`;
  для single-file публикации нужен `IncludeNativeLibrariesForSelfExtract=true`).
- `ViewModels\SettingsViewModel.cs` + `Views\SettingsView.xaml` (правая колонка,
  карточка «Фон и прозрачность») — галерея шаблонов, загрузка/удаление своих
  фонов, слайдеры прозрачности и затемнения, выбор цвета шаблонов.

## Частые проблемы

- `ISCC.exe was not found` — не установлен Inno Setup 6; установи командой
  `winget` выше.
- Файл `publish\ZOC-Setup.exe` или `bin\...\ZOC.exe` заблокирован — закрыт
  запущенный ZOC/установщик или мешает антивирус. Проверь
  `Get-Process ZOC,ZOC-Setup -ErrorAction SilentlyContinue`.
- «Встроенный установщик не найден» — оболочка собрана не через
  `build-installer.ps1 -Full`.
- Тихий режим не сработал — смотри `%TEMP%\ZOC-Setup-silent-*.log` и
  `%TEMP%\ZOC-Setup-silent-error.log`; журнал обычной установки лежит в
  `%TEMP%\ZOC-Setup-<дата>-<pid>.log` и показывается на экране ошибки.
- Проверка решения перед финальной сборкой:

  ```powershell
  $env:DOTNET_CLI_UI_LANGUAGE = "en"
  dotnet build Zoc.slnx -c Release --no-restore -v q
  ```

  Ожидается 0 ошибок и 0 предупреждений.
- Исходники в UTF-8; русский текст редактируй через инструменты с явной
  UTF-8-кодировкой, чтобы не получить mojibake в PowerShell.
