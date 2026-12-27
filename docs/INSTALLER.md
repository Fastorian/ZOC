# Установщик ZOC: архитектура, сборка, тестирование

Актуально для версии **2.0.0**. Документ описывает новый установщик ZOC:
тёмную WPF-оболочку (`src\Zoc.Installer`) со встроенным классическим
установщиком Inno Setup (`installer\ZocSetup.iss`).

Краткая памятка для AI-агента лежит в корне: [`AGENTS.md`](../AGENTS.md).

## Быстрый старт

Все команды выполняются из корня проекта в PowerShell.

```powershell
# 1. Проверить окружение
dotnet --version
Test-Path "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"

# 2. Собрать приложение, портативный exe, установщик и контрольные суммы
powershell -NoProfile -ExecutionPolicy Bypass -File .\build-installer.ps1 -Full
```

Если `Test-Path` вернул `False`, установи Inno Setup 6:

```powershell
winget install --id JRSoftware.InnoSetup -e --silent --accept-package-agreements --accept-source-agreements
```

После установки `ISCC.exe` появится в
`%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`; скрипт также ищет его в
`C:\Program Files (x86)\Inno Setup 6\ISCC.exe`.

### Требования к машине сборки

- Windows 10/11 x64.
- .NET 10 SDK (проверка: `dotnet --version`).
- Inno Setup 6 (компилятор `ISCC.exe`).
- PowerShell 5.1+ (скрипты запускаются через `powershell.exe`).
- Доступ к NuGet при первой сборке (пакеты `NAudio`, `Microsoft.Web.WebView2`
  для `Zoc.App`). Для самого `Zoc.Installer` внешние NuGet-пакеты не нужны.
- Права администратора для самой сборки не требуются.

### Что перенести на другой компьютер

Нужен весь проект, а не только `publish\ZOC-Setup.exe`: исходники, скрипты и
ассеты. Минимально значимые для установщика пути:

- `build-installer.ps1`, `hash-publish.ps1`, `Zoc.slnx`;
- `src\Zoc.App`, `src\Zoc.Core`, `src\Zoc.TgService`, `src\Zoc.Installer`;
- `installer\` (включая `ZocSetup.iss`, `assets\` и `make-assets.ps1`);
- `README.md`, `LICENSE`, `AGENTS.md`, `docs\INSTALLER.md`.

Папки `bin`, `obj`, `dist`, `publish`, `artifacts` можно не переносить — они
создаются сборкой (в `publish` лежат только готовые артефакты). Если проект
переносится через git, `bin/`, `obj/`, `dist/`, `artifacts/` уже исключены
в `.gitignore`.

## Что делает `build-installer.ps1 -Full`

Скрипт выполняет шаги по порядку:

1. **Публикация приложения** `src\Zoc.App\Zoc.App.csproj` в `dist\ZOC`:
   self-contained single-file `ZOC.exe` для `win-x64` со встроенными
   `TgWsProxyConsole.exe` и Telegram-службой (`.NET 10` внутри).
2. **Портативная сборка** framework-dependent `ZOC.exe` → `dist\portable`,
   затем копируется в `publish\ZOC.exe` (требует .NET 10 Desktop Runtime).
3. Копирование `README.md` и `LICENSE` в `dist\ZOC`.
4. **Внутренний установщик Inno Setup**:

   ```powershell
   ISCC.exe /DOutputBase=ZOC-Setup-inner /DSetupOutputDir=<artifacts\inner> /DSelfContained=1 installer\ZocSetup.iss
   ```

   Результат: `artifacts\inner\ZOC-Setup-inner.exe` — обычный установщик Inno
   с тихой установкой, деинсталлятором, ярлыками и записью в реестре.
5. **WPF-оболочка** `src\Zoc.Installer\Zoc.Installer.csproj` публикуется как
   self-contained single-file `win-x64`:

   ```powershell
   dotnet publish src\Zoc.Installer\Zoc.Installer.csproj -c Release -r win-x64 --self-contained true `
     -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
     -p:InnerSetupPath="<artifacts\inner\ZOC-Setup-inner.exe>" `
     -p:InnerPayloadBytes="<размер dist\ZOC\ZOC.exe>" `
     -p:DebugType=None -p:DebugSymbols=false -o artifacts\installer
   ```

   `InnerSetupPath` встраивает Inno-установщик ресурсом
   `ZOC-Setup-inner.exe`, `InnerPayloadBytes` попадает в метаданные сборки
   (`ZocPayloadBytes`) и используется для оценки прогресса по размеру
   устанавливаемого `ZOC.exe`. Готовый `artifacts\installer\ZOC-Setup.exe`
   копируется в `publish\ZOC-Setup.exe`.
6. `hash-publish.ps1` пишет `publish\SHA256SUMS.txt` для `ZOC.exe` и
   `ZOC-Setup.exe`.

### Релизные артефакты

| Файл | Что это |
|---|---|
| `publish\ZOC-Setup.exe` | Новый установщик: WPF-оболочка (self-contained) + встроенный Inno Setup. Версия 2.0.0, ~161 МБ (161 346 638 байт). |
| `publish\ZOC.exe` | Портативный framework-dependent exe, ~72 МБ (71 801 475 байт). Нужен .NET 10 Desktop Runtime. |
| `publish\SHA256SUMS.txt` | SHA-256 и размеры обоих exe. |
| `dist\ZOC\ZOC.exe` | Self-contained приложение (~103 МБ, 103 374 024 байт), которое кладёт внутрь Inno-установщик. |
| `artifacts\inner\ZOC-Setup-inner.exe` | Промежуточный Inno-установщик. |
| `artifacts\installer\ZOC-Setup.exe` | Промежуточная копия WPF-оболочки. |

Для GitHub-релиза нужны три файла из `publish`: `ZOC.exe`, `ZOC-Setup.exe`,
`SHA256SUMS.txt`. Автообновление ZOC ищет в релизе `*Setup*.exe` и `ZOC.exe`;
при наличии `SHA256SUMS.txt` проверяет контрольную сумму.

### Про `-Full` и компактный режим

- `-Full` — релизный режим: self-contained приложение и установщик, ничего
  доустанавливать на машине пользователя не нужно. **Используй только его** для
  релиза и для этой документации.
- Без `-Full` скрипт собирает компактный вариант: имя установщика
  `ZOC-Setup-compact.exe`, а внутреннее приложение framework-dependent (может
  потребовать .NET 10). `hash-publish.ps1` при этом всё равно ориентирован на
  `publish\ZOC-Setup.exe`, поэтому для релиза компактный режим не используй.

## Архитектура

```text
publish\ZOC-Setup.exe                      WPF-оболочка, self-contained single-file
  └─ embedded resource ZOC-Setup-inner.exe  Inno Setup (тихая установка, ярлыки, uninstall)
       └─ dist\ZOC\ZOC.exe                  приложение ZOC (self-contained, .NET 10, TgWsProxy)
            └─ TgWsProxyConsole.exe         встроено в ZOC.exe
```

### WPF-оболочка (`src\Zoc.Installer`)

- **`App.xaml.cs`** — точка входа. Если в аргументах есть `/VERYSILENT`,
  `/SILENT` (или вариант с `-`), запускается `SilentInstaller.Run` без создания
  окна; иначе создаётся `MainWindow`. Глобальные исключения UI показываются
  `MessageBox` и завершают процесс с кодом 1.
- **`MainWindow.xaml`** — окно 940×672, безрамочное, с прозрачным фоном,
  скруглённой оболочкой и тенью. Содержит палитру (акцент `#CDB9FF`, тёмный
  фон), стили кнопок, чекбокса, поля пути и прогресс-бара, четыре экрана
  (`WelcomePage`, `OptionsPage`, `ProgressPage`, `FinishPage`) и оверлей ошибки
  (`ErrorContentPanel`). Шрифт — Google Sans из `Assets\Fonts`.
- **`Controls\ContourBackground.cs`** — фон: градиент, лавандовые свечения и
  тонкие замкнутые контуры. Медленно вращается через `RotateTransform` из
  `MainWindow`, если в системе включены анимации.
- **`MainWindow.xaml.cs`** — вся логика окна:
  - переходы между экранами (`ShowPage`) с плавным появлением и сдвигом,
    индикатор шагов в шапке;
  - перетаскивание окна за шапку, кнопки «свернуть» и «закрыть»; во время
    установки закрытие заблокировано (`Window_Closing` отменяет Alt+F4,
    кнопка закрытия disabled);
  - `Enter` запускает основное действие, если фокус не на видимом элементе
    управления; `Esc` — назад/закрыть;
  - выбор папки: `OpenFolderDialog`; если выбранная папка не называется `ZOC`,
    добавляется подпапка `ZOC`. При первом запуске подставляется прошлая папка
    установки из реестра (`InstallLocation` ключа
    `...\Uninstall\{A7B4C1D2-3E5F-4A6B-8C9D-0E1F2A3B4C5D}_is1`), если она
    существует, иначе `%ProgramFiles%\ZOC`;
  - валидация пути (`TryNormalizeDirectory`): полный путь, не корень диска,
    не файл, длина до 230 символов, проверка недопустимых символов по сегментам;
  - `StartInstallationAsync`: извлечение встроенного установщика в
    `%TEMP%\ZOC-Setup\<guid>`, запуск с `Verb=runas`, ожидание выхода,
    обновление прогресса, обработка отмены UAC (Win32Exception с кодом 1223),
    экран ошибки с кодом выхода и путём к журналу;
  - прогресс: таймер 33 мс, кольцевая дуга (`ProgressRingArc`), плавное
    следование за целью; цель растёт по времени и уточняется по реальному
    размеру `ZOC.exe`, появляющемуся в папке установки;
  - `FinishPage`: путь установки, чекбокс «Запустить ZOC сейчас», кнопки
    «Открыть папку» и «Запустить ZOC»/«Завершить»;
  - временная папка извлечения удаляется в `finally`.
- **`InstallerPayload.cs`** — чтение встроенного ресурса
  `ZOC-Setup-inner.exe`, извлечение в `%TEMP%\ZOC-Setup\<guid>`, корректное
  экранирование аргументов (`Quote`, `QuoteIfNeeded`), очистка временной папки.
- **`SilentInstaller.cs`** — тихий режим для автообновления:
  - определяет `/VERYSILENT`, `/SILENT`, `-VERYSILENT`, `-SILENT`;
  - извлекает встроенный установщик, пересылает все исходные аргументы
    (с корректным quoting) и добавляет `/LOG="<temp>\ZOC-Setup-silent-...log"`,
    если `/LOG` не передан;
  - запускает через `InnerSetupRunner` (с `runas`), ждёт завершения и
    возвращает код выхода Inno; при ошибке пишет
    `%TEMP%\ZOC-Setup-silent-error.log` и возвращает ненулевой код;
  - окно не создаётся, `ShutdownMode = OnExplicitShutdown`, выход через
    `Shutdown(exitCode)`.
- **`InnerSetupRunner.cs`** — запуск встроенного установщика:
  `UseShellExecute=true`, `Verb="runas"`, `WindowStyle=Hidden`. Переменная
  окружения `ZOC_SETUP_TEST_NO_ELEVATE=1` отключает `runas` — это тестовый
  шов для запуска тестовой сборки с `PrivilegesRequired=lowest` без UAC.
- **`Zoc.Installer.csproj`** — `AssemblyName=ZOC-Setup`, `Version=2.0.0`,
  `ApplicationManifest=app.manifest` (`asInvoker`), иконка `zoc.ico`,
  ресурсы `Assets\zoc.png`, `Assets\zoc.ico`, шрифты Google Sans из
  `src\Zoc.App\Assets\Fonts`, условный `EmbeddedResource` по
  `$(InnerSetupPath)`, `AssemblyMetadata ZocPayloadBytes` по
  `$(InnerPayloadBytes)`.

### Внутренний установщик (`installer\ZocSetup.iss`)

- `MyAppId` — `{{A7B4C1D2-3E5F-4A6B-8C9D-0E1F2A3B4C5D}`, менять нельзя.
- Автозакрытие запущенного ZOC: директива `AppMutex` не используется (иначе Inno
  завершается с ошибкой «Обнаружен запущенный экземпляр ZOC» ещё до попытки
  закрыть приложение). Функция `KillRunningZoc` в `InitializeSetup` и
  `PrepareToInstall` проверяет mutex `Local\ZOC.CSharp.SingleInstance`, завершает
  процессы `ZOC.exe` командой `taskkill /F /IM ZOC.exe` (намеренно без `/T`,
  чтобы не задеть процесс автообновления) и ждёт освобождения mutex. Inner
  запускается с правами администратора, поэтому может закрыть и elevated-ZOC.
  WPF-оболочка при запущенном ZOC показывает в прогрессе сообщение, что
  программа будет закрыта автоматически.
- `SetupOutputDir` — необязательный preprocessor-define (по умолчанию
  `..\publish`), используется скриптом сборки.
- `PrivilegesRequired=admin`, `DefaultDirName={autopf}\ZOC`,
  `UsePreviousAppDir=yes`, `ArchitecturesAllowed=x64compatible`.
- Задача `desktopicon`, ярлыки в `{group}` и `{autodesktop}`, `[Run]` с
  `skipifsilent`, `[UninstallRun]` с остановкой ZOC/Telegram-прокси.
- `#ifdef SelfContained` — пропуск проверки/установки .NET 10 Desktop Runtime.
- `#ifdef TestInstall` — тестовый режим: отдельный `AppId`
  `{B8E5D2E3-4F60-4B7C-9D0E-1F2A3B4C5D6E}`, группа ярлыков
  «ZOC Installer Test», `PrivilegesRequired=lowest`, `DefaultDirName={tmp}\ZOC`,
  `OutputBaseFilename=ZOC-Setup-Test`, без `[UninstallRun]`. В релизной сборке
  не активен.
- `[Code]` — загрузка шрифта Google Sans для интерактивного мастера (нужна
  только при отладке inner-установщика и в тестовом режиме; в релизе inner
  всегда запускается тихо).

### Аргументы, с которыми оболочка запускает inner

```text
/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /CLOSEAPPLICATIONS
/DIR="C:\Program Files\ZOC"
/MERGETASKS="desktopicon"            (или "!desktopicon", если галочка снята)
/LOG="C:\Users\<user>\AppData\Local\Temp\ZOC-Setup-YYYYMMDD-HHMMSS-<pid>.log"
```

Автообновление (`AppUpdateService.ApplyAndRestart`) запускает
`publish\ZOC-Setup.exe` с `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART` и ждёт
код возврата. В этом режиме работает `SilentInstaller`, аргументы уходят в
inner без изменений, а код возврата inner возвращается вызывающему процессу.

## Версия и релиз

Версия должна совпадать в трёх местах:

1. `src\Zoc.App\Zoc.App.csproj` — `<Version>2.0.0</Version>`;
2. `src\Zoc.Installer\Zoc.Installer.csproj` — `<Version>2.0.0</Version>`;
3. `installer\ZocSetup.iss` — `#define MyAppVersion "2.0.0"`.

Дополнительно при выпуске:

- обнови упоминания версии/размера в `README.md` и при необходимости в
  `docs\INSTALLER.md` / `AGENTS.md`;
- `app.manifest` (`assemblyIdentity version`) на работу не влияет, но можно
  синхронизировать;
- экран приветствия и метаданные exe берут версию из сборки автоматически;
  после изменения `Version` пересобери через `build-installer.ps1 -Full`;
- загрузи в GitHub-релиз `publish\ZOC.exe`, `publish\ZOC-Setup.exe`,
  `publish\SHA256SUMS.txt`.

Проверка метаданных после сборки:

```powershell
Get-ChildItem publish\ZOC-Setup.exe, publish\ZOC.exe | ForEach-Object {
    $v = $_.VersionInfo
    "{0}: {1} ({2} b) FileVersion={3} ProductVersion={4}" -f $_.Name, $_.LastWriteTime, $_.Length, $v.FileVersion, $v.ProductVersion
}
Get-Content publish\SHA256SUMS.txt
```

Ожидается `FileVersion=2.0.0.0`, `ProductVersion=2.0.0` и совпадение хешей с
`SHA256SUMS.txt`.

## Тестирование

### Важно про безопасность

Не запускай релизный `publish\ZOC-Setup.exe` и не нажимай в нём «Установить»,
если не хочешь менять реальную установку ZOC. Оболочка читает прошлую папку из
реестра и по умолчанию подставит её (например, `C:\ZOC`). Для проверок
используется отдельная тестовая сборка:

- inner собирается с `/DTestInstall=1` — у него другой `AppId`, другой имя
  файла (`ZOC-Setup-Test.exe`), установка идёт в `%TEMP%\ZOC` по умолчанию и
  не требует прав администратора;
- тестовая WPF-оболочка публикуется во временную папку и запускается с
  `ZOC_SETUP_TEST_NO_ELEVATE=1`, чтобы не появлялся запрос UAC;
- в UI-тесте обязательно поменяй путь установки на временную папку (например,
  `%TEMP%\zoc-setup-test\installed\ZOC`) — не оставляй `C:\ZOC`;
- после теста удали тестовую установку её же `unins000.exe`.

Тестовая сборка читает payload из `dist\ZOC`, поэтому сначала выполни
`build-installer.ps1 -Full` (или убедись, что `dist\ZOC\ZOC.exe` актуален).

### Сборка тестового установщика

```powershell
$root = (Get-Location).Path
$testRoot = Join-Path $env:TEMP "zoc-setup-test"
if (Test-Path $testRoot) { Remove-Item $testRoot -Recurse -Force }

$iscc = Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $iscc)) { $iscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" }

# 1. Тестовый inner: отдельный AppId, lowest privileges, ZOC-Setup-Test.exe
$innerDir = Join-Path $testRoot "inner"
New-Item -ItemType Directory -Force $innerDir | Out-Null
& $iscc "/DTestInstall=1" "/DSetupOutputDir=$innerDir" (Join-Path $root "installer\ZocSetup.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
$testInner = Join-Path $innerDir "ZOC-Setup-Test.exe"

# 2. Тестовая WPF-оболочка со встроенным тестовым inner
$wrapperDir = Join-Path $testRoot "wrapper"
$payloadBytes = (Get-Item (Join-Path $root "dist\ZOC\ZOC.exe")).Length
$env:DOTNET_CLI_UI_LANGUAGE = "en"
dotnet publish "src\Zoc.Installer\Zoc.Installer.csproj" -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -p:InnerSetupPath="$testInner" -p:InnerPayloadBytes="$payloadBytes" `
  -p:DebugType=None -p:DebugSymbols=false -o $wrapperDir
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
```

### UI-сценарий

```powershell
$env:ZOC_SETUP_TEST_NO_ELEVATE = "1"
$testWrapper = Join-Path $testRoot "wrapper\ZOC-Setup.exe"
$testInstall = Join-Path $testRoot "installed\ZOC"
Start-Process -FilePath $testWrapper
```

Далее вручную или через UI-автоматизацию:

1. «Начать» → экран настроек. Проверь, что шаг в шапке `02 / 03`, поле пути
   редактируется, «Обзор…» открывает диалог выбора папки, галочка ярлыка
   переключается.
2. Замени путь на `$testInstall` (обязательно!), при желании сними галочку
   «Создать ярлык на рабочем столе» — тогда на рабочем столе ничего не
   появится.
3. «Установить» → должны пройти этапы «Готовим установку…» →
   «Ожидаем подтверждение…» (коротко) → «Распаковываем файлы…» /
   «Копируем ZOC…» → «Завершаем установку…» → экран «Готово — ZOC установлен!».
4. Проверь `Test-Path "$testInstall\ZOC.exe"` и наличие `unins000.exe`,
   `README.md`, `LICENSE`. В меню «Пуск» должна появиться группа
   «ZOC Installer Test», в `HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\`
   — ключ `{B8E5D2E3-4F60-4B7C-9D0E-1F2A3B4C5D6E}_is1`.
5. Переключи «Запустить ZOC сейчас»: кнопка меняется на «Запустить ZOC» ↔
   «Завершить», подпись под заголовком меняется на «Ярлык уже ждёт в меню
   «Пуск»», если галочка рабочего стола была снята. «Завершить» закрывает
   установщик.
6. Убедись, что в `%TEMP%\ZOC-Setup` не осталось папок извлечения.

Скриншоты для проверки вёрстки удобно снимать через
`System.Drawing.Graphics.CopyFromScreen` по прямоугольнику окна
(`GetWindowRect`), предварительно подняв окно на передний план.

### Тихий сценарий (как в автообновлении)

```powershell
$env:ZOC_SETUP_TEST_NO_ELEVATE = "1"
$testWrapper = Join-Path $testRoot "wrapper\ZOC-Setup.exe"
$silentInstall = Join-Path $testRoot "silent_install\ZOC"
$p = Start-Process -FilePath $testWrapper `
  -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/DIR=$silentInstall" `
  -PassThru -Wait
"exit=$($p.ExitCode)"
Test-Path "$silentInstall\ZOC.exe"
Get-ChildItem $env:TEMP -Filter 'ZOC-Setup-silent-*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
```

Ожидается: код возврата `0`, окно не появляется, файлы установлены, в
`%TEMP%` есть журнал `ZOC-Setup-silent-*.log` с записями inner-установщика,
временная папка извлечения удалена. При ошибке смотри
`%TEMP%\ZOC-Setup-silent-error.log`.

### Удаление тестовой установки

```powershell
foreach ($dir in @(
    (Join-Path $testRoot "installed\ZOC"),
    (Join-Path $testRoot "silent_install\ZOC"))) {
    $unins = Join-Path $dir "unins000.exe"
    if (Test-Path $unins) {
        Start-Process -FilePath $unins -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART' -Wait
    }
}
Remove-Item $testRoot -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item Env:ZOC_SETUP_TEST_NO_ELEVATE -ErrorAction SilentlyContinue
```

После удаления не должно остаться группы «ZOC Installer Test» в меню «Пуск»
и ключа `HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{B8E5D2E3-4F60-4B7C-9D0E-1F2A3B4C5D6E}_is1`.
Реальный ключ `HKLM` с `AppId {A7B4C1D2-3E5F-4A6B-8C9D-0E1F2A3B4C5D}` и
реальная папка установки при этом не меняются.

### Что нельзя автоматизировать без UAC

Повышение прав (`Verb=runas`) и отмена запроса UAC проверяются только
вручную на машине с интерактивным рабочим столом: при отмене UAC
`Process.Start` выбрасывает `Win32Exception` с `NativeErrorCode == 1223`,
оболочка возвращается на экран настроек с сообщением «Установка отменена.
Чтобы продолжить, подтвердите запрос прав администратора.». В тестовой сборке
этот путь не воспроизводится, так как `runas` отключён переменной
`ZOC_SETUP_TEST_NO_ELEVATE`.

## Изменение интерфейса оболочки

- Палитра и стили — в `Window.Resources` файла `MainWindow.xaml`. Акцент:
  `#CDB9FF`, hover `#DDD0FF`, pressed `#B7A0F3`, тёмный текст на акценте
  `#131019`. Фон рисует `ContourBackground` (`#0C0D15` → `#07080D`).
- Шрифт — `AppFont` из `App.xaml`
  (`pack://application:,,,/Assets/Fonts/#Google Sans`); веса 400/500/700
  подключены как ресурсы в csproj.
- `Foreground` у `Window` задан через `DynamicResource`: `StaticResource` в
  атрибутах `Window` не видит кисти из `Window.Resources` и падает при
  загрузке окна.
- Страницы лежат в `Grid Grid.Row="1"` внутри `ShellContent`:
  `WelcomePage`, `OptionsPage`, `ProgressPage`, `FinishPage`. Показ —
  `ShowPage(WizardPage.X, backward: ...)`, переключение шагов —
  `UpdateStepIndicator`.
- `ProgressPage` содержит два слоя: `ProgressContentPanel` и
  `ErrorContentPanel` (оверлей ошибки).
- Иконка приложения — `src\Zoc.App\Assets\zoc.ico`; для отображения в WPF
  используется `Assets\zoc.png` (128×128) и `Assets\zoc.ico` (иконка окна).
- Анимации фона, орбиты и переходов отключаются, если
  `SystemParameters.ClientAreaAnimation == false`.
- Не добавляй `ToolTip` в `MusicView.xaml` — это отдельное требование к
  разделу музыки; к установщику оно не относится.

### Как добавить новый экран или шаг

1. Добавь `Grid x:Name="..." Visibility="Collapsed"` в `Grid Grid.Row="1"` и
   значение в `enum WizardPage`.
2. Расширь `ShowPage` (сопоставление страницы и `UIElement`) и `_pages` в
   конструкторе.
3. При необходимости обнови `UpdateStepIndicator` и `HandlePrimaryEnter` /
   `Window_PreviewKeyDown`.
4. Для новой кнопки-primary переиспользуй `PrimaryButtonStyle`, для
   второстепенной — `GhostButtonStyle`.

## Отладка и частые проблемы

| Симптом | Причина и решение |
|---|---|
| `ISCC.exe was not found` | Не установлен Inno Setup 6. Установи через `winget` (см. «Быстрый старт»). Скрипт ищет только `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe` и `C:\Program Files (x86)\Inno Setup 6\ISCC.exe`. |
| `MSB3021`/`MSB3026`: не удаётся скопировать `ZOC.exe` или `ZOC-Setup.exe` | Файл занят запущенным ZOC, установщиком или антивирусом. Проверь `Get-Process ZOC,ZOC-Setup`; не убивай пользовательский ZOC без необходимости. |
| Оболочка при установке пишет «Встроенный установщик не найден…» | Установщик собран обычным `dotnet build`/`dotnet publish` без `InnerSetupPath`. Пересобери через `build-installer.ps1 -Full`. |
| После `dotnet build Zoc.slnx` `ZOC-Setup.exe` в `bin` меньше (~0,5 МБ) | Это нормально: обычная сборка компилирует оболочку без встроенного inner. Релизный файл — только `publish\ZOC-Setup.exe` после `-Full`. |
| Тихий режим не устанавливает/возвращает ненулевой код | Смотри `%TEMP%\ZOC-Setup-silent-*.log` (журнал inner) и `%TEMP%\ZOC-Setup-silent-error.log` (ошибка оболочки, например отмена UAC). Проверь, что в аргументах есть `/VERYSILENT` или `/SILENT`. |
| Ошибка на экране установки | Текст ошибки и код выхода показаны на экране; путь к журналу inner — `%TEMP%\ZOC-Setup-<дата>-<pid>.log`. Коды 2/5 — отмена, 1 — сбой запуска, 3/4 — критическая ошибка. |
| Прогресс замер на ~82–90% | Inner ещё завершает установку (создаёт `unins000`, ярлыки). Если процесс завис, проверь журнал; таймер продолжает обновлять время. |
| В `publish\SHA256SUMS.txt` неверные суммы | `hash-publish.ps1` считает `publish\ZOC.exe` и `publish\ZOC-Setup.exe`; для релиза используй только `-Full`. |
| После изменения версии один из exe показывает старую | Обнови все три места (`Zoc.App.csproj`, `Zoc.Installer.csproj`, `ZocSetup.iss`) и пересобери `-Full`. |
| `dotnet restore` падает при публикации | Нужен доступ к NuGet для `Zoc.App`; проверь сеть/прокси или кэш NuGet. Для `Zoc.Installer` внешние пакеты не требуются. |

## Чек-лист перед публикацией релиза 

- [ ] Версия совпадает в `Zoc.App.csproj`, `Zoc.Installer.csproj`, `ZocSetup.iss`.
- [ ] `dotnet build Zoc.slnx -c Release --no-restore -v q` — 0 ошибок, 0 предупреждений.
- [ ] `build-installer.ps1 -Full` завершился с кодом `0`.
- [ ] `publish\ZOC-Setup.exe` имеет `FileVersion=2.0.0.0`/`ProductVersion=2.0.0` и запускается как обычное приложение (без запроса UAC до нажатия «Установить»).
- [ ] `publish\SHA256SUMS.txt` соответствует фактическим файлам.
- [ ] Пройден UI-тест на тестовой сборке (`/DTestInstall=1`) и тихий тест `/VERYSILENT`.
- [ ] Тестовая установка удалена; реальная установка ZOC не затронута.
- [ ] В GitHub-релиз загружены `publish\ZOC.exe`, `publish\ZOC-Setup.exe`, `publish\SHA256SUMS.txt`.

## Шаблон первого сообщения агенту на другом ПК

Если агент не прочитал `AGENTS.md` автоматически, напиши:

> Прочитай `AGENTS.md` и `docs/INSTALLER.md`. Пересобери ZOC и установщик
> командой `.\build-installer.ps1 -Full` и покажи пути, размеры, версии и
> SHA-256 из `publish\SHA256SUMS.txt`.

На другом ПК должны быть установлены .NET 10 SDK и Inno Setup 6; сам проект
должен быть перенесён целиком, включая `src\Zoc.Installer` и
`installer\ZocSetup.iss`.
