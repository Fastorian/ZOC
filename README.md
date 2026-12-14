# ZOC

ZOC — приложение для Windows, которое объединяет управление интернет-доступом
(zapret, WARP, Telegram-прокси) и полноценный музыкальный плеер.
<img width="1919" height="1031" alt="image" src="https://github.com/user-attachments/assets/83ae9e97-8439-4ea8-af67-4e52a8d1b88c" />

## Возможности


- **Zapret** — готовые стратегии обхода, проверка сервисов, автозапуск и восстановление настроек.
- **WARP** — подключение Cloudflare WARP, регистрация и резервные узлы.
- **Telegram-прокси** — локальный MTProto-прокси, режим службы Windows, настройки и диагностика.
- **Музыка** — Яндекс Музыка и VK, любимые треки, очередь, рекомендации, тексты, эквалайзер.
- **Плеер** — адаптивный полноэкранный режим, обложки, анимационные фоны, караоке,
  видео-фон с YouTube и синхронизация с треком.
- **Оформление** — темы, шрифты, яркость, выбор фона.
- **Обновления** — проверка новых версий в настройках.

## Требования

- Windows 10/11 x64 (1809 или новее).
- Microsoft Edge WebView2 Runtime — нужен для видео-фона (обычно уже установлен).
- Права администратора — для работы с zapret, WARP и службой Telegram-прокси.

## Установка

В папке `publish`:

- `ZOC-Setup.exe` — установщик. .NET 10 и `TgWsProxyConsole.exe` уже внутри.
- `ZOC.exe` — портативная версия. Тоже self-contained, ничего доустанавливать не нужно.

Настройки и данные хранятся в `%LOCALAPPDATA%\ZapretControl` и не пропадают
при обновлении. Портативная версия может хранить данные рядом с `ZOC.exe` в папке `data`.

## Обновление

Откройте **Настройки → О программе → Проверить обновления**.
Если в репозитории есть новая версия, приложение предложит обновиться,
скачает её и перезапустится.

Репозиторий: <https://github.com/simplygaineager-ui/ZOC>

## Сборка

```powershell
dotnet build Zoc.slnx -c Release
```

Портативная self-contained сборка:

```powershell
dotnet publish src/Zoc.App/Zoc.App.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:EmbedTgProxy=true `
  -p:EmbedWarp=false -p:DebugType=None -p:DebugSymbols=false -o publish
```

Установщик (Inno Setup 6):

```powershell
.\build-installer.ps1 -Full
```

Скрипт собирает `publish\ZOC.exe` и `publish\ZOC-Setup.exe`.

## Данные и приватность

- Приложение не отправляет телеметрию.
- Токены, настройки и история хранятся только локально.
- Для поиска видео используются публичные страницы YouTube; видео воспроизводится
  через официальный встроенный плеер WebView2.
- Для проверки обновлений выполняется запрос к GitHub API.

## Благодарности

- [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) — обход блокировок.
- [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) — Telegram WebSocket-прокси (MIT).
- Cloudflare WARP.
- YouTube — воспроизведение видео через официальный embed.

## Лицензия

Проект распространяется по лицензии MIT. Подробности — в файле [`LICENSE`](LICENSE).

## Дисклеймер

Используйте программу ответственно и соблюдайте законы своей страны,
правила сервисов и условия использования сетей.
