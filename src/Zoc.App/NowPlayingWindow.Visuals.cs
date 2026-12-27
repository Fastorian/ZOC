using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Zoc.App.Services;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class NowPlayingWindow : UserControl
{
    private async Task<bool> EnsureVideoInitializedAsync()
    {
        if (_videoInitialized && VideoBackground.CoreWebView2 is not null)
        {
            return true;
        }

        try
        {
            if (VideoBackground.CoreWebView2 is null)
            {
                await VideoBackground
                    .EnsureCoreWebView2Async()
                    .ConfigureAwait(true);
            }

            var core = VideoBackground.CoreWebView2
                       ?? throw new InvalidOperationException("WebView2 не инициализировался.");
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsBuiltInErrorPageEnabled = false;
            try
            {
                foreach (var domain in new[] { ".youtube.com", ".youtube-nocookie.com" })
                {
                    var cookie = core.CookieManager.CreateCookie(
                        "CONSENT",
                        "YES+cb",
                        domain,
                        "/");
                    cookie.IsSecure = true;
                    core.CookieManager.AddOrUpdateCookie(cookie);
                }
            }
            catch (Exception)
            {
                // Cookie API может быть недоступен до создания профиля.
            }
            if (!ReferenceEquals(core, _videoCore))
            {
                _videoCore = core;
                core.NavigationStarting += Video_NavigationStarting;
                core.NavigationCompleted += Video_NavigationCompleted;
                core.ProcessFailed += Video_ProcessFailed;
                core.AddWebResourceRequestedFilter(
                    "https://www.youtube.com/*",
                    CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter(
                    "https://www.youtube-nocookie.com/*",
                    CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += Video_WebResourceRequested;
                try
                {
                    await core.AddScriptToExecuteOnDocumentCreatedAsync(VideoDocumentCssScript)
                        .ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Без предварительного CSS интерфейс всё равно скроется после загрузки.
                }
            }

            VideoBackground.DefaultBackgroundColor = System.Drawing.Color.Black;
            _videoInitialized = true;
            return true;
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowVideoStatus("Для видео нужен Microsoft Edge WebView2 Runtime. Установите его и повторите.");
            DisableVideo(keepStatus: true);
            return false;
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
            return false;
        }
    }

    private async Task LoadYouTubeVideoAsync()
    {
        if (!_videoActive || _closing || _player.Current is not { } current)
        {
            return;
        }

        var generation = ++_videoGeneration;
        _videoPageReady = false;
        _videoUseWww = false;
        _videoSearchCts?.Cancel();
        _videoSearchCts?.Dispose();
        _videoSearchCts = new CancellationTokenSource();
        var token = _videoSearchCts.Token;
        _videoSyncTimer.Stop();
        if (!string.Equals(_videoTrackKey, current.Key, StringComparison.OrdinalIgnoreCase))
        {
            // Держим WebView видимым с нулевой прозрачностью: страница грузится,
            // а пользователь видит текущий фон, а не чёрный прямоугольник.
            PrepareVideoSurfaceForLoad();
            _ = ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');if(v){v.pause();}})()");
        }

        StartVideoBusy();

        // Поиск клипа (YouTube + Rutube параллельно) запускаем сразу, не дожидаясь
        // холодного старта WebView2 — так видео находится заметно быстрее.
        var searchTask = VideoSearchService.FindAsync(
            current.DisplayArtist,
            current.DisplayTitle,
            current.Duration,
            token);
        _ = searchTask.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        VideoCandidate? video;
        try
        {
            if (!_videoInitialized && !await EnsureVideoInitializedAsync().ConfigureAwait(true))
            {
                token.ThrowIfCancellationRequested();
                return;
            }

            if (!_videoActive || _closing || generation != _videoGeneration || token.IsCancellationRequested)
            {
                return;
            }

            video = await searchTask.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
            return;
        }

        if (!_videoActive || _closing || generation != _videoGeneration || token.IsCancellationRequested)
        {
            return;
        }

        if (video is null)
        {
            SuspendVideoPlayback();
            return;
        }

        _videoId = video.VideoId;
        _videoProvider = video.Source;
        _videoTrackKey = current.Key;
        var start = Math.Max(0, (int)Math.Floor(VideoTargetSeconds()));
        if (video.DurationSeconds > 0 && start >= video.DurationSeconds)
        {
            start %= video.DurationSeconds;
        }

        NavigateVideo(video.VideoId, start);
    }

    private void NavigateVideo(string videoId, int startSeconds)
    {
        if (!_videoInitialized || VideoBackground.CoreWebView2 is null)
        {
            return;
        }

        string url;
        if (_videoProvider == VideoSource.Rutube)
        {
            url = "https://rutube.ru/play/embed/" + Uri.EscapeDataString(videoId)
                  + "?autoplay=1&mute=1&autostartmute=true&autostart=true"
                  + "&hideControls=true&disableAdvertPlaying=true"
                  + "&disablePictureInPicture=true";
        }
        else
        {
            var origin = _videoUseWww
                ? "https://www.youtube.com"
                : "https://www.youtube-nocookie.com";
            url = origin + "/embed/"
                      + Uri.EscapeDataString(videoId)
                      + "?autoplay=1&mute=1&controls=0&rel=0&modestbranding=1"
                      + "&playsinline=1&iv_load_policy=3&fs=0&disablekb=1&enablejsapi=1"
                      + "&origin=" + Uri.EscapeDataString(origin)
                      + "&widget_referrer=https%3A%2F%2Fwww.youtube.com"
                      + "&start=" + Math.Max(0, startSeconds).ToString(
                          System.Globalization.CultureInfo.InvariantCulture)
                      + "&vq=" + _videoQuality;
        }
        _videoPageReady = false;
        _videoNavigationId = 0;
        try
        {
            VideoBackground.CoreWebView2.Navigate(url);
        }
        catch (Exception)
        {
            SuspendVideoPlayback();
        }
    }

    private void Video_NavigationStarting(
        object? sender,
        CoreWebView2NavigationStartingEventArgs e)
    {
        if (!_videoActive || _closing)
        {
            return;
        }

        // NavigationStarting для WebView2 — это верхнеуровневая навигация.
        // Запоминаем любой переход, включая редиректы, чтобы не потерять
        // завершение загрузки встроенного плеера.
        _videoNavigationId = e.NavigationId;
    }

    private void Video_WebResourceRequested(
        object? sender,
        CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            var host = new Uri(e.Request.Uri).Host;
            var origin = host.Contains("nocookie", StringComparison.OrdinalIgnoreCase)
                ? "https://www.youtube-nocookie.com"
                : "https://www.youtube.com";
            e.Request.Headers.SetHeader("Referer", origin + "/");
        }
        catch (Exception)
        {
            // Заголовки может менять только сам запрос.
        }
    }

    private async void Video_NavigationCompleted(
        object? sender,
        CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!_videoActive || _closing || _videoId is null
            || _videoNavigationId == 0
            || e.NavigationId != _videoNavigationId)
        {
            return;
        }

        var source = VideoBackground.Source?.ToString() ?? string.Empty;
        if (!Uri.TryCreate(source, UriKind.Absolute, out var sourceUri))
        {
            return;
        }

        var hostOk = _videoProvider == VideoSource.Rutube
            ? sourceUri.Host.Equals("rutube.ru", StringComparison.OrdinalIgnoreCase)
              || sourceUri.Host.EndsWith(".rutube.ru", StringComparison.OrdinalIgnoreCase)
            : sourceUri.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
              || sourceUri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
              || sourceUri.Host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase);
        if (!hostOk)
        {
            return;
        }

        var generation = _videoGeneration;
        var trackKey = _videoTrackKey;
        if (!e.IsSuccess)
        {
            InvalidateCurrentVideo();
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }

        // Ждём не просто <video>, а готовый к показу кадр.
        var becameReady = false;
        for (var attempt = 0; attempt < 26; attempt++)
        {
            if (VideoContextChanged(generation, trackKey))
            {
                return;
            }

            var ready = await ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');"
                + "return (v&&v.readyState>=2&&v.videoWidth>0)?1:0;})()")
                .ConfigureAwait(true);
            if (ready?.Trim().Trim('"') == "1")
            {
                becameReady = true;
                break;
            }

            await Task.Delay(200).ConfigureAwait(true);
        }

        if (VideoContextChanged(generation, trackKey))
        {
            return;
        }

        if (!becameReady)
        {
            // Ролик не дал кадр (встраивание запрещено/эфир/битая ссылка):
            // помечаем его неудачным для любого источника, чтобы подобрать следующий клип.
            InvalidateCurrentVideo();
            if (_videoProvider == VideoSource.Rutube)
            {
                // Rutube-плеер не отдал кадр: считаем ролик нерабочим.
                InvalidateCurrentVideo();
            }

            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }

        var hasVideo = await ExecuteVideoScriptAsync(
            "(function(){return document.querySelector('video')?1:0;})()")
            .ConfigureAwait(true);
        if (hasVideo?.Trim().Trim('"') != "1")
        {
            InvalidateCurrentVideo();
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }

        await ApplyVideoQualityAsync().ConfigureAwait(true);
        await SeekVideoAsync(VideoTargetSeconds(), _player.IsPlaying && !IsHostWindowInactive)
            .ConfigureAwait(true);
        await HideYouTubeChromeAsync().ConfigureAwait(true);

        if (VideoContextChanged(generation, trackKey))
        {
            return;
        }

        StopVideoBusy();
        _videoPageReady = true;
        _videoProcessFailures = 0;
        ShowVideoSurface(animate: true);
        VideoStatusHost.Visibility = Visibility.Collapsed;
        _videoStatusTimer.Stop();
        if (IsHostWindowInactive)
        {
            _videoPausedForHostInactive = true;
        }
        else
        {
            _videoSyncTimer.Start();
        }

        _ = CheckVideoErrorAsync();
    }

    private bool VideoContextChanged(int generation, string? trackKey) =>
        !_videoActive
        || _closing
        || generation != _videoGeneration
        || !string.Equals(trackKey, _videoTrackKey, StringComparison.OrdinalIgnoreCase)
        || !string.Equals(trackKey, _player.Current?.Key, StringComparison.OrdinalIgnoreCase);

    private async Task CheckVideoErrorAsync()
    {
        var generation = _videoGeneration;
        var trackKey = _videoTrackKey;
        var track = _player.Current;
        foreach (var delayMs in new[] { 3000, 7000 })
        {
            await Task.Delay(delayMs).ConfigureAwait(true);
            if (!_videoActive
                || _closing
                || _videoId is null
                || track is null
                || generation != _videoGeneration
                || !string.Equals(trackKey, _videoTrackKey, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(track.Key, _player.Current?.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_videoProvider == VideoSource.Rutube)
            {
                var state = await ExecuteVideoScriptAsync(RutubeErrorScript)
                    .ConfigureAwait(true);
                if (!_videoActive
                    || generation != _videoGeneration
                    || _videoId is null
                    || string.Equals(state?.Trim().Trim('"'), "ok", StringComparison.Ordinal))
                {
                    continue;
                }

                InvalidateCurrentVideo();
                SuspendVideoPlayback();
                TryRetryVideo();
                return;
            }

            var error = await ExecuteVideoScriptAsync(
                "(function(){try{var p=document.getElementById('movie_player');"
                + "var d=p&&p.getVideoData?p.getVideoData():null;"
                + "return ((d&&d.isPlayable===false)"
                + "||document.querySelector('.player-unavailable,.ytp-error,"
                + "'[class*=\"interstitialViewModelError\"]'))?1:0;"
                + "}catch(e){return 0;}})()")
                .ConfigureAwait(true);
            if (!_videoActive
                || generation != _videoGeneration
                || _videoId is null
                || !string.Equals(error?.Trim().Trim('"'), "1", StringComparison.Ordinal))
            {
                continue;
            }

            if (!_videoUseWww)
            {
                // Ошибка 153 часто зависит от домена встраивания: пробуем www.youtube.com.
                _videoUseWww = true;
                HideVideoSurface();
                StartVideoBusy();
                NavigateVideo(
                    _videoId,
                    Math.Max(0, (int)Math.Floor(VideoTargetSeconds())));
                return;
            }

            InvalidateCurrentVideo();
            SuspendVideoPlayback();
            TryRetryVideo();
            return;
        }
    }

    private const string RutubeErrorScript =
        "(function(){try{var v=document.querySelector('video');"
        + "if(!v){return 'missing';}if(v.error){return 'error';}"
        + "var t=(document.body?document.body.innerText:'').toLowerCase();"
        + "if(t.indexOf('недоступ')>=0||t.indexOf('не найдено')>=0"
        + "||t.indexOf('удален')>=0||t.indexOf('удалён')>=0"
        + "||t.indexOf('ошибка воспроиз')>=0){return 'text';}"
        + "return 'ok';}catch(e){return 'ok';}})()";

    private void Video_ProcessFailed(
        object? sender,
        CoreWebView2ProcessFailedEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _videoInitialized = false;
        SuspendVideoPlayback();
        if (_videoCore is { } core)
        {
            try
            {
                core.NavigationStarting -= Video_NavigationStarting;
                core.NavigationCompleted -= Video_NavigationCompleted;
                core.ProcessFailed -= Video_ProcessFailed;
                core.WebResourceRequested -= Video_WebResourceRequested;
            }
            catch (Exception)
            {
                // Ядро уже могло быть уничтожено.
            }

            _videoCore = null;
        }

        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
        {
            RecreateVideoControl();
        }

        if (!_videoActive || _videoRestarting)
        {
            return;
        }

        _videoProcessFailures++;
        if (_videoProcessFailures > 2)
        {
            SuspendVideoPlayback();
            return;
        }

        _videoRestarting = true;
        _ = RestartVideoAsync();
    }

    private void RecreateVideoControl()
    {
        try
        {
            VideoBackground.Dispose();
        }
        catch (Exception)
        {
            // Старый контрол мог уже быть уничтожен.
        }

        VideoHost.Children.Clear();
        var control = new WebView2CompositionControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            IsHitTestVisible = false,
            Focusable = false,
            DefaultBackgroundColor = System.Drawing.Color.Black,
            CreationProperties = _videoCreationProperties,
        };
        VideoBackground = control;
        VideoHost.Children.Add(control);
        _videoCore = null;
        _videoInitialized = false;
        _videoPageReady = false;
    }

    private async Task RestartVideoAsync()
    {
        try
        {
            var generation = _videoGeneration;
            await Task.Delay(600).ConfigureAwait(true);
            if (!_videoActive || _closing || generation != _videoGeneration)
            {
                return;
            }

            PrepareVideoSurfaceForLoad();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (!await EnsureVideoInitializedAsync())
            {
                return;
            }

            if (!_videoActive || _closing)
            {
                return;
            }

            _videoSyncTimer.Start();
            await LoadYouTubeVideoAsync();
        }
        finally
        {
            _videoRestarting = false;
        }
    }

    private async Task ApplyVideoQualityAsync()
    {
        var quality = NormalizeVideoQuality(_videoQuality);
        var script =
            "(function(){try{var p=document.getElementById('movie_player');"
            + "if(p&&p.setPlaybackQualityRange){p.setPlaybackQualityRange('"
            + quality
            + "');}if(p&&p.setPlaybackQuality){p.setPlaybackQuality('"
            + quality
            + "');}}catch(e){}})();";
        await ExecuteVideoScriptAsync(script).ConfigureAwait(true);
    }

    private double VideoTargetSeconds() =>
        Math.Max(0, _player.PositionSeconds);

    private async Task SetVideoPlaybackAsync(bool play)
    {
        if (!_videoActive)
        {
            return;
        }

        var seconds = VideoTargetSeconds()
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var speed = Math.Clamp(_player.Speed, 0.5, 2.0)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var action = play ? "v.play();" : "v.pause();";
        var script =
            "(function(){var v=document.querySelector('video');if(!v){return;}"
            + "v.muted=true;v.playbackRate=" + speed + ";"
            + "var target=" + seconds + ";"
            + "var d=v.duration||0;if(d>0&&target>=d){"
            + "target=target%d;}"
            + "if(Math.abs(v.currentTime-target)>2){v.currentTime=target;}"
            + action
            + "})();";
        await ExecuteVideoScriptAsync(script).ConfigureAwait(true);
    }

    private async Task SeekVideoAsync(double seconds, bool play)
    {
        var value = Math.Max(0, seconds)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var speed = Math.Clamp(_player.Speed, 0.5, 2.0)
            .ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        var action = play ? "v.play();" : "v.pause();";
        var script =
            "(function(){var v=document.querySelector('video');if(!v){return;}"
            + "v.muted=true;v.playbackRate=" + speed + ";var target=" + value + ";"
            + "var d=v.duration||0;if(d>0&&target>=d){"
            + "target=target%d;}"
            + "v.currentTime=target;" + action + "})();";
        await ExecuteVideoScriptAsync(script).ConfigureAwait(true);
    }

    private const string VideoDocumentCssScript =
        "(function(){var css='html,body{background:#000!important;overflow:hidden!important;}'"
        + "+'.ytp-chrome-top,.ytp-chrome-bottom,.ytp-gradient-top,.ytp-gradient-bottom,'"
        + "+'.ytp-title,.ytp-title-channel,.ytp-watermark,.ytp-youtube-button,'"
        + "+'.ytp-pause-overlay,.ytp-cards-teaser,.ytp-ce-element,.ytp-ce-covering-overlay,'"
        + "+'.ytp-impression-link,.ytp-share-button,.ytp-watch-later-button,'"
        + "+'.ytp-large-play-button,.ytp-cued-thumbnail-overlay,.ytp-scroll-min,'"
        + "+'.ytp-endscreen-content,.ytp-suggestion-set,.caption-window,'"
        + "+'.ytp-caption-window-container,.ytp-caption-segment,'"
        + "+'.ytp-ad-overlay-container,.ytp-ad-player-overlay,.ytp-ad-image-overlay,'"
        + "+'.ytp-ad-progress-list,.ytp-ad-text,.ytp-ad-preview-container,'"
        + "+'.ytp-ad-skip-button,.ytp-skip-ad-button,.ytp-ad-skip-button-modern,'"
        + "+'.ytp-paid-content-overlay,.ytp-bezel-text-wrapper{display:none!important;visibility:hidden!important;opacity:0!important;}';"
        + "var extra='[class*=\"desktop-controls-layout-module\"],[class*=\"header-module\"],"
        + "[class*=\"progress-bar-module\"],[class*=\"controls-gradient-module\"],"
        + "[class*=\"right-side-layout-module\"],[class*=\"advert-banner-module\"],"
        + "[class*=\"age-disclaimer\"],[class*=\"info-layer-module\"],"
        + "[class*=\"channel-subscription-module\"],[class*=\"disclaimers-queue-module\"],"
        + "[class*=\"toast-module\"],[class*=\"share-button-module\"],"
        + "[class*=\"logo-control-button-module\"],[class*=\"settings-module\"],"
        + "[class*=\"footer-module\"],[class*=\"promo-module\"],"
        + "[class*=\"recommend\"],[class*=\"related\"],[class*=\"similar\"],"
        + "[class*=\"suggest\"],[class*=\"pause\"],[class*=\"endscreen\"],"
        + "[class*=\"end-screen\"],[class*=\"notice\"],[class*=\"warning\"],"
        + "[class*=\"social\"],[class*=\"banner\"],"
        + "[class*=\"title-module\"]"
        + "{display:none!important;visibility:hidden!important;opacity:0!important;}';"
        + "var s=document.createElement('style');s.textContent=css+extra;"
        + "(document.head||document.documentElement).appendChild(s);"
        + "function zocFindVideo(root,d){try{var v=root.querySelector&&root.querySelector('video');if(v){return v;}var all=root.querySelectorAll?root.querySelectorAll('*'):[];for(var i=0;i<all.length;i++){var sh=all[i].shadowRoot;if(sh&&d<5){v=zocFindVideo(sh,d+1);if(v){return v;}}}}catch(e){}return null;}"
        + "function zocChain(v){var keep=[],n=v;while(n){keep.push(n);var p=n.parentElement;if(!p&&n.getRootNode){var r=n.getRootNode();if(r&&r.host){p=r.host;}}n=p;}return keep;}"
        + "function zocScrubRoot(root,keep){try{var all=root.querySelectorAll?root.querySelectorAll('*'):[];for(var i=0;i<all.length;i++){var el=all[i];if(el.tagName==='STYLE'||el.tagName==='SCRIPT'){continue;}var onPath=keep.indexOf(el)>=0;var text=(el.innerText||'').toLowerCase();var noise=!el.querySelector('video')&&(text.indexOf('facebook')>=0||text.indexOf('instagram')>=0||text.indexOf('смотреть на rutube')>=0||text.indexOf('rutube')>=0);if(!onPath||noise){el.style.setProperty('visibility','hidden','important');}if(el.shadowRoot){zocScrubRoot(el.shadowRoot,keep);}}}catch(e){}}"
        + "window.__zocScrub=function(){try{var v=zocFindVideo(document,0);if(!v){return;}var keep=zocChain(v);for(var i=0;i<keep.length;i++){keep[i].style.setProperty('visibility','visible','important');}v.style.setProperty('pointer-events','none');v.muted=true;zocScrubRoot(document,keep);}catch(e){}};"
        + "window.__zocScrub();"
        + "window.__zocScrubPaused=false;"
        + "window.__zocScrubOn=function(){window.__zocScrubPaused=false;window.__zocScrub();};"
        + "window.__zocScrubOff=function(){window.__zocScrubPaused=true;try{if(window.__zocScrubTimer){clearInterval(window.__zocScrubTimer);window.__zocScrubTimer=0;}}catch(e){}try{if(window.__zocScrubObserver){window.__zocScrubObserver.disconnect();window.__zocScrubObserver=null;}}catch(e){}};"
        + "try{var mo=new MutationObserver(function(){if(window.__zocScrubPaused||window.__zocScrubPending){return;}window.__zocScrubPending=true;setTimeout(function(){window.__zocScrubPending=false;if(!window.__zocScrubPaused){window.__zocScrub();}},250);});mo.observe(document.documentElement,{childList:true,subtree:true});window.__zocScrubObserver=mo;}catch(e){}"
        + "try{document.addEventListener('pause',function(){if(!window.__zocScrubPaused){window.__zocScrub();}},true);document.addEventListener('play',function(){if(!window.__zocScrubPaused){window.__zocScrub();}},true);document.addEventListener('click',function(){if(!window.__zocScrubPaused){setTimeout(function(){if(!window.__zocScrubPaused){window.__zocScrub();}},30);}},true);}catch(e){}"
        + "if(!window.__zocScrubTimer){window.__zocScrubTimer=setInterval(function(){if(!window.__zocScrubPaused){window.__zocScrub();}},1000);}"
        + "})();";

    private void StartVideoBusy()
    {
        _videoBusyTimer?.Stop();
        _videoBusyTimer?.Start();
        if (_videoBusy)
        {
            return;
        }

        _videoBusy = true;
        VideoGlyph.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                From = 1.0,
                To = 0.3,
                Duration = TimeSpan.FromMilliseconds(620),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        VideoButton.ToolTip = "Видео · загрузка…";
    }

    private void StopVideoBusy()
    {
        if (!_videoBusy)
        {
            return;
        }

        _videoBusy = false;
        _videoBusyTimer?.Stop();
        VideoGlyph.BeginAnimation(OpacityProperty, null);
        VideoGlyph.Opacity = 1;
        VideoButton.ToolTip = "Видео · ПКМ — качество";
    }

    private void ShowVideoSurface(bool animate)
    {
        _videoSurfaceVisible = true;
        VideoHost.Visibility = Visibility.Visible;
        if (_videoActive)
        {
            VideoChromeMask.Visibility = Visibility.Visible;
        }

        VideoHost.BeginAnimation(OpacityProperty, null);
        if (!animate)
        {
            VideoHost.Opacity = 1;
            UpdateLiveBackgroundState();
            UpdateVinylRendering();
            return;
        }

        VideoHost.Opacity = 0;
        VideoHost.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation
            {
                To = 1,
                Duration = TimeSpan.FromMilliseconds(420),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void PrepareVideoSurfaceForLoad()
    {
        _videoSurfaceVisible = false;
        VideoHost.Visibility = Visibility.Visible;
        VideoHost.BeginAnimation(OpacityProperty, null);
        VideoHost.Opacity = 0;
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void HideVideoSurface()
    {
        _videoSurfaceVisible = false;
        VideoHost.BeginAnimation(OpacityProperty, null);
        VideoHost.Opacity = 1;
        VideoHost.Visibility = Visibility.Collapsed;
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void InvalidateCurrentVideo()
    {
        if (_videoId is not { Length: > 0 } failedId)
        {
            return;
        }

        if (_player.Current is { } track)
        {
            VideoSearchService.Invalidate(
                track.DisplayArtist,
                track.DisplayTitle,
                _videoProvider,
                failedId);
        }
    }

    private void SuspendVideoPlayback()
    {
        StopVideoBusy();
        _videoGeneration++;
        _videoSearchCts?.Cancel();
        _videoSearchCts?.Dispose();
        _videoSearchCts = null;
        _videoPrefetchCts?.Cancel();
        _videoId = null;
        _videoTrackKey = null;
        _videoPageReady = false;
        _videoNavigationId = 0;
        _videoPausedForHostInactive = false;
        _videoSyncTimer.Stop();
        _ = ExecuteVideoScriptAsync(
            "(function(){try{if(window.__zocScrubOff){window.__zocScrubOff();}}catch(e){}var v=document.querySelector('video');if(v){v.pause();}})()");
        HideVideoSurface();
        VideoChromeMask.Visibility = Visibility.Collapsed;
        UpdateLiveBackgroundState();
        UpdateVinylRendering();
    }

    private void TryRetryVideo()
    {
        if (_closing)
        {
            return;
        }

        if (_videoRetryCount >= 2)
        {
            SuspendVideoPlayback();
            return;
        }

        _videoRetryCount++;
        _ = LoadYouTubeVideoAsync();
    }

    private Task HideYouTubeChromeAsync()
    {
        const string script =
            "(function(){try{if(window.__zocScrub){window.__zocScrub();}}catch(e){}"
            + "var sels=['.ytp-chrome-top','.ytp-chrome-bottom','.ytp-gradient-top',"
            + "'.ytp-gradient-bottom','.ytp-title','.ytp-title-channel','.ytp-watermark',"
            + "'.ytp-youtube-button','.ytp-pause-overlay','.ytp-cards-teaser','.ytp-ce-element',"
            + "'.ytp-impression-link','.ytp-share-button','.ytp-watch-later-button',"
            + "'.ytp-large-play-button','.ytp-cued-thumbnail-overlay','.ytp-scroll-min'];"
            + "sels.forEach(function(s){document.querySelectorAll(s).forEach(function(e){"
            + "e.style.setProperty('display','none','important');"
            + "e.style.setProperty('visibility','hidden','important');});});"
            + "var skip=document.querySelector('.ytp-ad-skip-button,.ytp-skip-ad-button,.ytp-ad-skip-button-modern');"
            + "if(skip){skip.click();}"
            + "try{var p=document.getElementById('movie_player');"
            + "if(p&&p.unloadModule){p.unloadModule('captions');}"
            + "if(p&&p.setOption){p.setOption('captions','track',{});}}catch(e){}"
            + "var v=document.querySelector('#movie_player video')||document.querySelector('video');"
            + "if(v){v.style.setProperty('pointer-events','none');"
            + "v.muted=true;"
            + "var keep=[];var n=v;"
            + "while(n){keep.push(n);n=n.parentElement;}"
            + "keep.forEach(function(e){e.style.setProperty('visibility','visible','important');});"
            + "Array.prototype.forEach.call(document.querySelectorAll('body *'),function(e){"
            + "if(keep.indexOf(e)<0&&e.style.getPropertyValue('visibility')!=='hidden'){"
            + "e.style.setProperty('visibility','hidden','important');}"
            + "});}"
            + "document.documentElement.style.background='#000';"
            + "document.body.style.background='#000';})()";
        return ExecuteVideoScriptAsync(script);
    }

    private async Task SyncVideoPositionAsync()
    {
        if (!_videoActive
            || _videoSyncing
            || !_videoPageReady
            || _videoBusy
            || _videoId is null
            || !string.Equals(
                _videoTrackKey,
                _player.Current?.Key,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _videoSyncing = true;
        try
        {
            var raw = await ExecuteVideoScriptAsync(
                "(function(){var v=document.querySelector('video');if(!v){return '';}"
                + "return [Math.round(v.currentTime*10)/10,v.duration||0,v.paused?1:0].join('|');})()")
                .ConfigureAwait(true);
            var parts = raw?.Trim('"').Split('|');
            if (parts is { Length: >= 3 }
                && double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var videoPosition)
                && double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var videoDuration))
            {
                var paused = parts[2] == "1";
                var shouldPlay = _player.IsPlaying;
                var target = Math.Max(0, VideoTargetSeconds());
                if (videoDuration > 0 && target >= videoDuration)
                {
                    target %= videoDuration;
                }

                if ((shouldPlay && paused)
                    || (!shouldPlay && !paused)
                    || Math.Abs(videoPosition - target) > 2.0)
                {
                    await SeekVideoAsync(target, play: shouldPlay).ConfigureAwait(true);
                }
            }
        }
        finally
        {
            _videoSyncing = false;
        }
    }

}
