using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Zoc.Core;

namespace Zoc.App;

/// <summary>
/// Окно решения современной VK ID капчи через WebView2.
/// Перехватывает success_token из ответа captchaNotRobot.check и возвращает его вызывающему коду.
/// </summary>
public partial class VkCaptchaWindow : Window
{
    private const string InterceptScript = """
        (function () {
            if (window.__zocVkCaptchaHooked) { return; }
            window.__zocVkCaptchaHooked = true;
            window.__zocVkSuccessToken = window.__zocVkSuccessToken || null;

            function capture(data) {
                try {
                    if (!data) { return; }
                    var candidates = [
                        data.response && data.response.success_token,
                        data.response && data.response.successToken,
                        data.success_token,
                        data.successToken,
                        data.response && data.response.data && data.response.data.success_token,
                        data.response && data.response.data && data.response.data.successToken
                    ];
                    for (var i = 0; i < candidates.length; i++) {
                        if (candidates[i]) {
                            window.__zocVkSuccessToken = String(candidates[i]);
                            return;
                        }
                    }
                    if (typeof data === 'string') {
                        var match = data.match(/["']?success_?token["']?\s*[:=]\s*["']([^"']+)["']/i);
                        if (match) { window.__zocVkSuccessToken = match[1]; }
                    }
                } catch (e) { }
            }

            try {
                var originalFetch = window.fetch;
                if (originalFetch) {
                    window.fetch = async function () {
                        var response = await originalFetch.apply(this, arguments);
                        try {
                            response.clone().json().then(capture).catch(function () { });
                        } catch (e) { }
                        return response;
                    };
                }
            } catch (e) { }

            try {
                var originalOpen = XMLHttpRequest.prototype.open;
                var originalSend = XMLHttpRequest.prototype.send;
                XMLHttpRequest.prototype.open = function (method, url) {
                    this.__zocVkUrl = url;
                    return originalOpen.apply(this, arguments);
                };
                XMLHttpRequest.prototype.send = function () {
                    this.addEventListener('load', function () {
                        try { capture(JSON.parse(this.responseText)); } catch (e) { }
                    });
                    return originalSend.apply(this, arguments);
                };
            } catch (e) { }
        })();
        """;

    private const string PollScript = """
        (function () {
            try {
                if (window.__zocVkSuccessToken) { return String(window.__zocVkSuccessToken); }
                var match = String(location.href).match(/[?&#]success_token=([^&]+)/);
                if (match) { return decodeURIComponent(match[1]); }
            } catch (e) { }
            return '';
        })();
        """;

    private readonly string _url;
    private readonly DispatcherTimer _pollTimer;
    private bool _started;
    private bool _finished;

    public VkCaptchaWindow(string url)
    {
        _url = url;
        InitializeComponent();
        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        _pollTimer.Tick += PollTimer_Tick;
    }

    public string? Result { get; private set; }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        try
        {
            var dataFolder = Path.Combine(AppPaths.DataDir, "cache", "webview2-vk");
            Directory.CreateDirectory(dataFolder);
            CaptchaWeb.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = dataFolder,
            };
            await CaptchaWeb.EnsureCoreWebView2Async();
            var core = CaptchaWeb.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            await core.AddScriptToExecuteOnDocumentCreatedAsync(InterceptScript);
            core.SourceChanged += Core_SourceChanged;
            core.Navigate(_url);
            _pollTimer.Start();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось открыть окно подтверждения VK: " + ex.Message;
        }
    }

    private void Core_SourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (_finished || CaptchaWeb.CoreWebView2 is null)
        {
            return;
        }

        TryTakeTokenFromUrl(CaptchaWeb.CoreWebView2.Source);
    }

    private bool TryTakeTokenFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            url,
            @"[?&#]success_token=([^&]+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        var token = Uri.UnescapeDataString(match.Groups[1].Value);
        CompleteCaptcha(token);
        return true;
    }

    private void CompleteCaptcha(string? token)
    {
        if (_finished || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        _finished = true;
        Result = token.Trim();
        _pollTimer.Stop();
        try
        {
            if (IsVisible)
            {
                DialogResult = true;
            }
            else
            {
                Close();
            }
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }

    private async void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (_finished || CaptchaWeb.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            var raw = await CaptchaWeb.CoreWebView2.ExecuteScriptAsync(PollScript);
            var token = JsonSerializer.Deserialize<string>(raw);
            if (string.IsNullOrWhiteSpace(token))
            {
                return;
            }

            CompleteCaptcha(token);
        }
        catch (Exception)
        {
            // Окно могло быть уже закрыто пользователем.
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // Окно уже отпущено.
            }
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _finished = true;
        _pollTimer.Stop();
        try
        {
            if (IsVisible)
            {
                DialogResult = false;
            }
            else
            {
                Close();
            }
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _finished = true;
        _pollTimer.Stop();
        try
        {
            CaptchaWeb.Dispose();
        }
        catch (Exception)
        {
            // WebView2 мог не успеть инициализироваться.
        }
    }
}
