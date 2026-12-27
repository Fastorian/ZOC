using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Выполняет запрос к oauth.vk.com/token из настоящего Chromium (WebView2).
/// VK отклоняет запросы с TLS/HTTP-отпечатком .NET HttpClient ответом
/// «9;Flood control», поэтому токен запрашивается так же, как в браузере
/// (vkpymusic для этого использует curl_cffi с impersonate="chrome110").
/// </summary>
public sealed class VkTokenBrowserTransport : IDisposable
{
    private const string BlankPage = "https://oauth.vk.com/blank.html";
    // Как в vkpymusic: VK ждёт User-Agent официального Android-клиента даже у браузерного запроса.
    private const string VkMobileUserAgent =
        "VKAndroidApp/4.13.1-1206 (Android 4.4.3; SDK 19; armeabi; ; ru)";

    private readonly Window? _owner;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private Window? _window;
    private WebView2? _web;
    private bool _initialized;
    private bool _blankLoaded;
    private bool _disposing;

    public VkTokenBrowserTransport(Window? owner)
    {
        _owner = owner;
    }

    public async Task<string> GetAsync(string url, CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await GetCoreAsync(url, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<string> GetCoreAsync(string url, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(true);
        if (!_blankLoaded)
        {
            await NavigateAsync(BlankPage, cancellationToken).ConfigureAwait(true);
            _blankLoaded = true;
        }

        var urlJson = JsonSerializer.Serialize(url);
        var startScript =
            "(function(){"
            + "window.__zocFetchDone=false;window.__zocFetchText='';"
            + "try{"
            + "fetch(" + urlJson + ",{method:'GET',credentials:'omit',cache:'no-store',"
            + "referrerPolicy:'no-referrer'})"
            + ".then(function(r){return r.text();})"
            + ".then(function(t){window.__zocFetchText=t;window.__zocFetchDone=true;})"
            + ".catch(function(e){window.__zocFetchText=JSON.stringify({error:'fetch_failed',"
            + "error_description:String(e)});window.__zocFetchDone=true;});"
            + "}catch(e){window.__zocFetchText=JSON.stringify({error:'fetch_failed',"
            + "error_description:String(e)});window.__zocFetchDone=true;}"
            + "})();";

        await RunOnUiAsync(async () =>
        {
            if (_web?.CoreWebView2 is null)
            {
                throw new InvalidOperationException("WebView2 не инициализирован.");
            }

            await _web.CoreWebView2.ExecuteScriptAsync(startScript);
        }).ConfigureAwait(true);

        var deadline = Environment.TickCount64 + 35000;
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(60, cancellationToken).ConfigureAwait(true);
            var raw = await RunOnUiAsync(async () =>
            {
                if (_web?.CoreWebView2 is null)
                {
                    return "null";
                }

                return await _web.CoreWebView2.ExecuteScriptAsync(
                    "window.__zocFetchDone ? window.__zocFetchText : null");
            }).ConfigureAwait(true);

            if (!string.IsNullOrEmpty(raw) && raw != "null" && raw != "undefined")
            {
                try
                {
                    return JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
                }
                catch (JsonException)
                {
                    return raw;
                }
            }

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("VK не ответил на запрос токена.");
            }
        }

        throw new OperationCanceledException(cancellationToken);
    }

    /// <summary>
    /// Переходит скрытым WebView2 на URL и возвращает текст страницы (JSON).
    /// Нужно для api.vk.com (auth.validatePhone): fetch с oauth.vk.com блокируется CORS,
    /// а .NET HttpClient VK часто отклоняет по TLS-отпечатку, из-за чего SMS не приходит.
    /// </summary>
    public async Task<string> GetByNavigationAsync(string url, CancellationToken cancellationToken)
    {
        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            return await GetByNavigationCoreAsync(url, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<string> GetByNavigationCoreAsync(string url, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(true);
        _blankLoaded = false;
        await NavigateAsync(url, cancellationToken).ConfigureAwait(true);
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var text = await RunOnUiAsync(async () =>
            {
                if (_web?.CoreWebView2 is null)
                {
                    return string.Empty;
                }

                var raw = await _web.CoreWebView2.ExecuteScriptAsync(
                    "(document.readyState === 'complete' && document.body && document.body.innerText) ? document.body.innerText : ''");
                try
                {
                    return JsonSerializer.Deserialize<string>(raw) ?? string.Empty;
                }
                catch (JsonException)
                {
                    return raw;
                }
            }).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(true);
        }

        return string.Empty;
    }

    private async Task EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initialized && _web?.CoreWebView2 is not null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await RunOnUiAsync(async () =>
        {
            if (_web?.CoreWebView2 is not null)
            {
                return;
            }

            var dataFolder = Path.Combine(AppPaths.DataDir, "cache", "webview2-vk-token");
            Directory.CreateDirectory(dataFolder);

            var web = new WebView2
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                CreationProperties = new CoreWebView2CreationProperties
                {
                    UserDataFolder = dataFolder,
                },
            };
            var window = new Window
            {
                Owner = _owner is { IsVisible: true } ? _owner : null,
                Width = 420,
                Height = 320,
                Left = -32000,
                Top = -32000,
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                Background = Brushes.White,
                Content = web,
            };
            window.Closing += (_, args) =>
            {
                if (!_disposing)
                {
                    args.Cancel = true;
                    window.Hide();
                }
            };
            _window = window;
            _web = web;
            window.Show();
            await web.EnsureCoreWebView2Async();
            web.CoreWebView2.Settings.UserAgent = VkMobileUserAgent;
            web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _initialized = true;
        }).ConfigureAwait(true);
    }

    private async Task NavigateAsync(string url, CancellationToken cancellationToken)
    {
        await RunOnUiAsync(async () =>
        {
            if (_web?.CoreWebView2 is null)
            {
                throw new InvalidOperationException("WebView2 не инициализирован.");
            }

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = false;
            ulong currentNavigationId = 0;
            void OnStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
            {
                // Учитываем только события текущей навигации: запоздавший NavigationCompleted
                // от отменённой/остановленной навигации не должен завершать следующий запрос.
                currentNavigationId = args.NavigationId;
            }

            void OnCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                if (currentNavigationId == 0 || args.NavigationId != currentNavigationId)
                {
                    return;
                }

                finished = true;
                if (args.IsSuccess)
                {
                    completion.TrySetResult(true);
                }
                else
                {
                    completion.TrySetException(new InvalidOperationException(
                        "Не удалось открыть страницу VK: " + args.WebErrorStatus));
                }
            }

            var core = _web.CoreWebView2;
            core.NavigationStarting += OnStarting;
            core.NavigationCompleted += OnCompleted;
            try
            {
                core.Navigate(url);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                using var cancelRegistration = cancellationToken.Register(
                    () => completion.TrySetCanceled(cancellationToken));
                using var timeoutRegistration = timeout.Token.Register(() =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        completion.TrySetException(new TimeoutException(
                            "VK не ответил вовремя. Проверьте интернет и попробуйте ещё раз."));
                    }
                });
                await completion.Task.ConfigureAwait(true);
            }
            finally
            {
                core.NavigationStarting -= OnStarting;
                core.NavigationCompleted -= OnCompleted;
                if (!finished)
                {
                    // Отменённую/зависшую навигацию останавливаем, чтобы она не завершилась
                    // уже во время следующего запроса и не перепутала NavigationCompleted.
                    try { core.Stop(); } catch (Exception) { }
                }
            }
        }).ConfigureAwait(true);
    }

    private static Task RunOnUiAsync(Func<Task> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return action();
        }

        if (dispatcher.CheckAccess())
        {
            return action();
        }

        return dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private static async Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return await action().ConfigureAwait(true);
        }

        if (dispatcher.CheckAccess())
        {
            return await action().ConfigureAwait(true);
        }

        return await dispatcher.InvokeAsync(action).Task.Unwrap().ConfigureAwait(true);
    }

    public void Dispose()
    {
        if (_disposing)
        {
            return;
        }

        _disposing = true;
        var window = _window;
        var web = _web;
        _window = null;
        _web = null;
        _initialized = false;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            CloseCore(window, web);
        }
        else
        {
            try
            {
                dispatcher.BeginInvoke(new Action(() => CloseCore(window, web)));
            }
            catch (Exception)
            {
                // Приложение уже закрывается.
            }
        }
    }

    private static void CloseCore(Window? window, WebView2? web)
    {
        try
        {
            web?.Dispose();
        }
        catch (Exception)
        {
            // WebView2 мог не успеть инициализироваться.
        }

        try
        {
            window?.Close();
        }
        catch (Exception)
        {
            // Окно уже закрыто.
        }
    }
}
