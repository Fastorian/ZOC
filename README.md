# ZOC
[Telegram канал проекта](https://t.me/+92nr1FRf4FRjMTIy)

ZOC — приложение для Windows, которое объединяет управление интернет-доступом
(zapret, WARP, Telegram-прокси) и полноценный музыкальный плеер.
<table>
  <tr>
    <td width="50%">
      <img src="https://github.com/user-attachments/assets/d084a64f-2983-43c8-b790-629327c857f9" alt="Главный экран" width="100%">
    </td>
    <td width="50%">
      <img src="https://github.com/user-attachments/assets/9e648174-1121-46f2-b4a4-3b65b2b348ae" alt="Музыка" width="100%">
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="https://github.com/user-attachments/assets/186362dd-a5ac-4914-97c8-1a167253b1ed" alt="Плеер" width="100%">
    </td>
    <td width="50%">
      <img src="https://github.com/user-attachments/assets/1ef8d1c1-1867-41c7-ba5e-da4a37f3597a" alt="Настройки" width="100%">
    </td>
  </tr>
</table>

## Возможности

- **Zapret** — готовые стратегии обхода, проверка сервисов, автозапуск и восстановление настроек.
- **WARP** — подключение Cloudflare WARP, регистрация и резервные узлы.
- **Telegram-прокси** — локальный MTProto-прокси, режим службы Windows, настройки и диагностика.
- **Очистка и службы** — очистка папки Temp, временных файлов драйверов AMD/Intel/NVIDIA, кэша обновлений, корзины и отчётов об ошибках; обратимое отключение Центра обновлений Windows, SmartScreen, Microsoft Defender (с автоматическим отключением защиты от подмены и закреплением настроек после перезагрузки), оптимизации доставки, телеметрии, рекламы и рекомендаций, фоновой записи Xbox Game Bar и веб-поиска Bing. Отключённые службы не запускаются после перезагрузки, пока пользователь сам не включит переключатель обратно.
- **Музыка** — Яндекс Музыка и VK, любимые треки, очередь, рекомендации, тексты, эквалайзер; перенос плейлистов и любимых между сервисами (умный поиск совпадений с защитой от лимитов VK); вход в VK по токену или по логину и паролю с 2FA (код из SMS/приложения VK, звонок или повторная отправка кода), Аудиопати для совместного прослушивания треков в локальной сети или виртуальной(Radmin VPN, Hamachi и т.п.).
- **Чарты** — топ-100 треков года, топ-100 по жанрам и топ-100 альбомов Яндекс Музыки.
- **Плеер** — адаптивный полноэкранный режим, обложки (включая персональные и глобальные
  фото, GIF и видео без звука), анимационные фоны, караоке, видео-фон с YouTube и Rutube
  и синхронизация с треком.
- **Оформление** — премиальный интерфейс с плавными переходами, акцентными подсветками и живым предпросмотром темы; темы, шрифты, прозрачность разделов и вкладок, анимированные и статичные фоны под цвет темы или трека, собственные фоны PNG/JPG/WEBP/GIF.
- **Обновления** — проверка новых версий в настройках.
- **Discord Rich Presence** — отображение текущего трека, исполнителя, источника и прогресса в Discord.

## Требования

- Windows 10/11 x64 (1809 или новее).
- Microsoft Edge WebView2 Runtime — нужен для видео-фона (обычно уже установлен).
- Права администратора — для работы с zapret, WARP и службой Telegram-прокси.


## Сборка

```powershell
dotnet build Zoc.slnx -c Release
```

Портативная компактная сборка (нужен .NET 10 Desktop Runtime):

```powershell
dotnet publish src/Zoc.App/Zoc.App.csproj -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=false -p:EmbedTgProxy=true `
  -p:EmbedWarp=false -p:DebugType=None -p:DebugSymbols=false -o publish
```

Установщик (WPF-оболочка `src\Zoc.Installer` + встроенный Inno Setup 6) —
self-contained, с .NET и TgWsProxy внутри:

```powershell
.\build-installer.ps1 -Full
```

Скрипт собирает `publish\ZOC.exe` (компактный) и `publish\ZOC-Setup.exe`
(self-contained). Для сборки нужен установленный Inno Setup 6; итоговый
установщик публикуется как self-contained single-file, поэтому .NET 10
Desktop Runtime на машине пользователя не требуется.

Подробное руководство по устройству, сборке и тестированию установщика —
[`docs/INSTALLER.md`](docs/INSTALLER.md).

## Данные и приватность

- Приложение не отправляет телеметрию.
- Токены, настройки и история хранятся только локально.
- Для поиска видео используются публичные страницы YouTube и Rutube; видео
  воспроизводится через официальный встроенный плеер WebView2.
- Для проверки обновлений выполняется запрос к GitHub API.

## Благодарности

- [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) — обход блокировок.
- [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) — Telegram WebSocket-прокси (MIT).
- Cloudflare WARP.
- YouTube и Rutube — воспроизведение видео через официальный embed.
- [krllmrzv/Sweetch]https://github.com/krllmrzv/Sweetch - конвертер файлов.


## Лицензия

Проект распространяется по лицензии MIT. Подробности — в файле [`LICENSE`](LICENSE).

## Дисклеймер

Используйте программу ответственно и соблюдайте законы своей страны,
правила сервисов и условия использования сетей.
