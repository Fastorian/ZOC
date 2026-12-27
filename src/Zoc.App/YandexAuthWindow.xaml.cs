using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Zoc.Core;

namespace Zoc.App;

/// <summary>
/// Вход в Яндекс Музыку через официальную OAuth-страницу Яндекса в WebView2.
/// Пароль вводится только на сайте Яндекса; окно перехватывает редирект
/// с access_token и возвращает токен вызывающему коду.
/// </summary>
public partial class YandexAuthWindow : Window
{
    private const string OAuthUrl =
        "https://oauth.yandex.ru/authorize?response_type=token&client_id=23cabbbdc6cd418abb4b39c32c41195d";

    private const string DataFolderPrefix = "webview2-yandex-auth";
    private readonly string? _dataFolder;
    private bool _initialized;
    private bool _initializing;
    private bool _finished;
    private bool _closing;

    public YandexAuthWindow()
    {
        InitializeComponent();
        try
        {
            var cacheRoot = Path.Combine(AppPaths.DataDir, "cache");
            Directory.CreateDirectory(cacheRoot);
            // Прошлые сессии не должны переживать закрытие окна: подчищаем оставшиеся профили входа.
            CleanupOldDataFolders(cacheRoot);
            // Отдельная папка на каждое открытие, чтобы фоновая очистка не задела новую попытку входа.
            var dataFolder = Path.Combine(
                cacheRoot,
                DataFolderPrefix + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dataFolder);
            _dataFolder = dataFolder;
            Browser.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = dataFolder,
            };
        }
        catch (Exception)
        {
            // Если папку создать не удалось, WebView2 использует стандартную.
        }
    }

    private static void CleanupOldDataFolders(string cacheRoot)
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(cacheRoot, DataFolderPrefix + "*"))
            {
                TryDeleteFolder(folder);
            }
        }
        catch (Exception)
        {
            // Очистка кэша входа не должна мешать открытию окна.
        }
    }

    private static void TryDeleteFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception)
        {
            // Папку может держать процесс WebView2; очистка повторится при следующем открытии.
        }
    }

    private static void DeleteFolderWithRetries(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                if (!Directory.Exists(folder))
                {
                    return;
                }

                try
                {
                    Directory.Delete(folder, recursive: true);
                    return;
                }
                catch (Exception)
                {
                    await Task.Delay(600).ConfigureAwait(false);
                }
            }

            TryDeleteFolder(folder);
        });
    }

    public string? Token { get; private set; }
    public string? ErrorMessage { get; private set; }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initializing || _initialized)
        {
            return;
        }

        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(400, work.Width - 40));
        Height = Math.Min(Height, Math.Max(480, work.Height - 40));
        try
        {
            Browser.DefaultBackgroundColor = System.Drawing.Color.White;
        }
        catch (Exception)
        {
            // Не критично для входа.
        }

        await InitializeAndNavigateAsync().ConfigureAwait(true);
    }

    private async Task InitializeAndNavigateAsync()
    {
        if (_initializing)
        {
            return;
        }

        _initializing = true;
        try
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            Browser.Visibility = Visibility.Visible;
            SetStatus("Загрузка страницы Яндекса…", isError: false);
            await Browser.EnsureCoreWebView2Async().ConfigureAwait(true);
            if (_closing || _finished)
            {
                return;
            }

            var core = Browser.CoreWebView2;
            if (!_initialized)
            {
                _initialized = true;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                try
                {
                    // Не сохраняем пароли и данные форм в профиле входа.
                    core.Settings.IsPasswordAutosaveEnabled = false;
                    core.Settings.IsGeneralAutofillEnabled = false;
                }
                catch (Exception)
                {
                    // Свойства недоступны в старых версиях WebView2 Runtime — профиль всё равно очищается.
                }
                core.NavigationStarting += Core_NavigationStarting;
                core.SourceChanged += Core_SourceChanged;
                core.NavigationCompleted += Core_NavigationCompleted;
                core.NewWindowRequested += Core_NewWindowRequested;
                core.WebMessageReceived += Core_WebMessageReceived;
                try
                {
                    // Подстраховка на случай, если WebView2 не отдаст fragment в Source/NavigationStarting.
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(
                        "(function(){try{var h=location.hash||'';var s=location.search||'';"
                        + "if(h.indexOf('access_token=')>=0||s.indexOf('access_token=')>=0"
                        + "||h.indexOf('error=')>=0||s.indexOf('error=')>=0){"
                        + "window.chrome.webview.postMessage(location.href);}}catch(e){}})();")
                        .ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Основной перехват редиректа всё равно работает через NavigationStarting/SourceChanged.
                }
            }

            try
            {
                // Чистим cookies/кэш перед новой попыткой входа, даже если окно открывается повторно.
                await core.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile)
                    .ConfigureAwait(true);
            }
            catch (Exception)
            {
                try
                {
                    core.CookieManager.DeleteAllCookies();
                }
                catch (Exception)
                {
                    // Не критично для открытия страницы входа.
                }
            }

            if (_closing || _finished)
            {
                return;
            }

            core.Navigate(OAuthUrl);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowInitializationError(
                "Не установлен Microsoft Edge WebView2 Runtime. Установите его или используйте ручной ввод токена.");
        }
        catch (Exception ex)
        {
            ShowInitializationError("Не удалось открыть страницу Яндекса: " + ex.Message);
        }
        finally
        {
            _initializing = false;
        }
    }

    private void ShowInitializationError(string message)
    {
        ErrorMessage = message;
        ErrorText.Text = message;
        try
        {
            Browser.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
            // ignore
        }

        ErrorPanel.Visibility = Visibility.Visible;
        SetStatus("Вход через встроенный браузер недоступен.", isError: true);
    }

    private void Core_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (TryHandleUri(e.Uri))
        {
            e.Cancel = true;
        }
    }

    private void Core_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (TryHandleUri(Browser.Source?.AbsoluteUri))
        {
            try
            {
                Browser.CoreWebView2?.Stop();
            }
            catch (Exception)
            {
                // ignore
            }
        }
    }

    private void Core_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_finished)
        {
            return;
        }

        if (e.IsSuccess)
        {
            SetStatus("Войдите в аккаунт Яндекс, чтобы продолжить.", isError: false);
        }
        else
        {
            SetStatus(
                "Не удалось загрузить страницу (" + e.WebErrorStatus + "). Проверьте интернет и нажмите «Обновить».",
                isError: true);
        }
    }

    private void Core_NewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        try
        {
            if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception)
        {
            // Ссылка необязательна для входа.
        }
    }

    private void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (e.TryGetWebMessageAsString() is { Length: > 0 } uri)
            {
                TryHandleUri(uri);
            }
        }
        catch (Exception)
        {
            // ignore
        }
    }

    private bool TryHandleUri(string? uri)
    {
        if (_finished || string.IsNullOrWhiteSpace(uri) || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (TryGetOAuthParameter(parsed, "access_token", out var token) && !string.IsNullOrWhiteSpace(token))
        {
            CompleteWithToken(token);
            return true;
        }

        if (TryGetOAuthParameter(parsed, "error", out var error) && !string.IsNullOrWhiteSpace(error))
        {
            CompleteWithError(MapOAuthError(error));
            return true;
        }

        return false;
    }

    private static bool TryGetOAuthParameter(Uri uri, string key, out string value)
    {
        value = string.Empty;
        foreach (var part in new[] { uri.Query, uri.Fragment })
        {
            if (string.IsNullOrEmpty(part))
            {
                continue;
            }

            var text = part.TrimStart('?', '#');
            foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                var name = separator >= 0 ? pair[..separator] : pair;
                if (!string.Equals(Uri.UnescapeDataString(name), key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var rawValue = separator >= 0 ? pair[(separator + 1)..] : string.Empty;
                value = Uri.UnescapeDataString(rawValue.Replace('+', ' '));
                return value.Length > 0;
            }
        }

        return false;
    }

    private static string MapOAuthError(string error) => error switch
    {
        "access_denied" => "Вход через Яндекс отменён.",
        "invalid_request" or "invalid_client" or "unauthorized_client" =>
            "Яндекс отклонил запрос авторизации. Попробуйте войти вручную с токеном.",
        _ => "Не удалось войти через Яндекс: " + error,
    };

    private void CompleteWithToken(string token)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        Token = token.Trim();
        Close();
    }

    private void CompleteWithError(string message)
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        ErrorMessage = message;
        Close();
    }

    private async void Reload_Click(object sender, RoutedEventArgs e)
    {
        if (_finished || _closing)
        {
            return;
        }

        if (!_initialized)
        {
            await InitializeAndNavigateAsync().ConfigureAwait(true);
            return;
        }

        try
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            Browser.Visibility = Visibility.Visible;
            Browser.Reload();
        }
        catch (Exception ex)
        {
            ShowInitializationError("Не удалось обновить страницу: " + ex.Message);
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void SetStatus(string text, bool isError)
    {
        StatusText.Text = text;
        try
        {
            StatusText.Foreground = (TryFindResource(isError ? "DangerBrush" : "MutedBrush") as Brush)
                                    ?? StatusText.Foreground;
        }
        catch (Exception)
        {
            // ignore
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        try
        {
            if (Browser.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= Core_NavigationStarting;
                core.SourceChanged -= Core_SourceChanged;
                core.NavigationCompleted -= Core_NavigationCompleted;
                core.NewWindowRequested -= Core_NewWindowRequested;
                core.WebMessageReceived -= Core_WebMessageReceived;
                try
                {
                    // Не оставляем сессию Яндекса в общем профиле после входа/отмены.
                    core.CookieManager.DeleteAllCookies();
                }
                catch (Exception)
                {
                    // ignore
                }
            }
        }
        catch (Exception)
        {
            // ignore
        }

        try
        {
            Browser.Dispose();
        }
        catch (Exception)
        {
            // WebView2 мог ещё не успеть инициализироваться.
        }

        // Убираем профиль входа с диска после завершения процесса WebView2;
        // если удалить сразу не выйдет, фоновая попытка повторится.
        DeleteFolderWithRetries(_dataFolder);

        base.OnClosed(e);
    }
}
