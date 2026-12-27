using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Zoc.App.Services;

namespace Zoc.App.ViewModels;

public sealed class ServiceTileRow : ObservableObject
{
    private static readonly Brush UncheckedBrush =
        new SolidColorBrush(Color.FromRgb(120, 126, 138));

    private static readonly HttpClient IconHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly ConcurrentDictionary<string, ImageSource?> LocalIconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Эти плитки нельзя убрать из сетки.</summary>
    private static readonly HashSet<string> ProtectedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube", "discord", "telegram",
    };

    private ServiceHealth _health = ServiceHealth.Unchecked;
    private string _detail = "Ещё не проверялось";
    private string _latencyText = string.Empty;
    private int _latencyMs;
    private bool _needsBrowserCheck;
    private ImageSource? _iconImage;

    public ServiceTileRow(ServiceDefinition definition)
    {
        Definition = definition;
        IconBackground = ParseBrush(definition.Color);
        if (!string.IsNullOrWhiteSpace(definition.IconUrl))
        {
            _ = LoadRemoteIconAsync(definition.IconUrl);
        }
        else if (LocalIconCache.TryGetValue(definition.Key, out var cachedIcon))
        {
            IconImage = cachedIcon;
        }
        else
        {
            // Локальные PNG декодируем в фоне, чтобы не задерживать создание
            // DashboardViewModel и первый кадр окна.
            _ = LoadLocalIconAsync(definition.Key);
        }
    }

    public ServiceDefinition Definition { get; }
    public string Key => Definition.Key;
    public string Name => Definition.Name;
    public string Icon => Definition.Icon;
    public ImageSource? IconImage
    {
        get => _iconImage;
        private set
        {
            if (Set(ref _iconImage, value))
            {
                OnPropertyChanged(nameof(HasIconImage));
            }
        }
    }

    public bool HasIconImage => IconImage is not null;
    public bool IsCustom => Definition.IsCustom;
    public bool IsProtected => ProtectedKeys.Contains(Key);
    public bool CanRemove => !IsProtected;

    /// <summary>Цвет буквы на цветном фоне бренда: тёмный на светлом, белый на тёмном.</summary>
    public Brush IconForeground
    {
        get
        {
            if (IconBackground is not SolidColorBrush brush)
            {
                return Brushes.White;
            }

            var color = brush.Color;
            var luminance = 0.299 * color.R + 0.587 * color.G + 0.114 * color.B;
            return luminance > 160 ? DarkGlyphBrush : Brushes.White;
        }
    }

    private static readonly Brush DarkGlyphBrush = CreateFrozen(30, 30, 34);

    private static Brush CreateFrozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
    public string SiteUrl => Definition.Points.FirstOrDefault()?.Url ?? string.Empty;
    public Brush IconBackground { get; }
    public string NavKey => Definition.NavKey;
    public string Tip => Definition.Tip;

    public ServiceHealth Health
    {
        get => _health;
        private set
        {
            if (Set(ref _health, value))
            {
                OnPropertyChanged(nameof(State));
                OnPropertyChanged(nameof(StateLabel));
                OnPropertyChanged(nameof(ShortStateLabel));
            }
        }
    }

    public string State => Health switch
    {
        ServiceHealth.Ok => "ok",
        ServiceHealth.Partial => "partial",
        ServiceHealth.Down => "down",
        ServiceHealth.Region => "region",
        _ => "unchecked",
    };

    public string StateLabel => Health switch
    {
        ServiceHealth.Ok => "работает",
        ServiceHealth.Partial => "с ограничениями",
        ServiceHealth.Down => "не открывается",
        ServiceHealth.Region => "закрыт в регионе",
        _ => "не проверялось",
    };

    /// <summary>Короткая подпись для плитки, чтобы она не обрезалась в узкой сетке.</summary>
    public string ShortStateLabel => Health switch
    {
        ServiceHealth.Ok => "работает",
        ServiceHealth.Partial => "ограничено",
        ServiceHealth.Down => "недоступен",
        ServiceHealth.Region => "регион",
        _ => "не проверено",
    };

    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    public string LatencyText
    {
        get => _latencyText;
        private set => Set(ref _latencyText, value);
    }

    public int LatencyMs
    {
        get => _latencyMs;
        private set
        {
            if (Set(ref _latencyMs, value))
            {
                OnPropertyChanged(nameof(LatencyLevel));
            }
        }
    }

    /// <summary>Цветовая группа пинга: good (&lt;150 мс), warn (&lt;300 мс), bad (300+ мс).</summary>
    public string LatencyLevel => LatencyMs switch
    {
        <= 0 => "none",
        < 150 => "good",
        < 300 => "warn",
        _ => "bad",
    };

    public bool NeedsBrowserCheck
    {
        get => _needsBrowserCheck;
        private set => Set(ref _needsBrowserCheck, value);
    }


    public string Hint => Health switch
    {
        ServiceHealth.Ok => $"{Tip}\n{Detail}. Сейчас сервис отвечает.",
        ServiceHealth.Partial => $"{Tip}\n{Detail}. Отвечает не всё — нажмите, чтобы узнать причину.",
        ServiceHealth.Down => $"{Tip}\n{Detail}. Сейчас сервис не отвечает — нажмите, чтобы найти решение.",
        ServiceHealth.Region => $"{Tip}\n{Detail}. Похоже на блокировку по региону — нажмите, чтобы найти решение.",
        _ => $"{Tip} Нажмите «Проверить», чтобы узнать состояние.",
    };

    public string Advice
    {
        get
        {
            var baseText = Health switch
            {
                ServiceHealth.Ok => $"{Name} открывается с текущими настройками.",
                ServiceHealth.Partial => $"{Name} работает частично. {Detail}.",
                ServiceHealth.Down => $"{Name} не отвечает. {Detail}.",
                ServiceHealth.Region => $"{Name} закрыт в регионе. {Detail}.",
                _ => $"{Name} ещё не проверялся.",
            };

            if (Health == ServiceHealth.Ok)
            {
                return baseText;
            }

            var action = Definition.Key is "avito" or "gosuslugi" or "vk" or "yandex"
                ? "Для российских сервисов VPN и zapret обычно не нужны. Проверьте DNS, "
                  + "сетевое подключение и попробуйте открыть сайт в браузере."
                : NavKey switch
                {
                    "dns" => "Проверьте DNS для нейросетей: иногда нужного адреса нет у DNS провайдера. "
                             + "Откройте вкладку DNS и попробуйте DoH-сервер (Cloudflare, DNS-AI) или проверку адресов.",
                    "zapret" => "Включите zapret или попробуйте другую стратегию обхода. "
                                + "Если сервис открывается только частично — проверьте Game Filter и IPset.",
                    "telegram" => "Проверьте Telegram-прокси: запустите его и подключите ссылку в Telegram. "
                                  + "Для медиа и звонков этого обычно достаточно.",
                    "network" => "Проверьте сетевое подключение и DNS. Если остальные сервисы работают — "
                                 + "проблема может быть на стороне сервиса.",
                    _ => "Проверьте сеть и DNS.",
                };

            return baseText + "\n\n" + action;
        }
    }

    public void Update(ServiceCheckResult result)
    {
        Health = result.Health;
        Detail = result.Detail;
        LatencyMs = (int)Math.Clamp(result.LatencyMs, 0, int.MaxValue);
        LatencyText = result.LatencyMs > 0 ? $"{result.LatencyMs} мс" : string.Empty;
        NeedsBrowserCheck = result.NeedsBrowserCheck;
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(Advice));
    }

    public void MarkChecking()
    {
        Health = ServiceHealth.Unchecked;
        Detail = "Проверяю…";
        LatencyMs = 0;
        LatencyText = string.Empty;
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(Advice));
    }

    private static Brush ParseBrush(string color)
    {
        try
        {
            var value = (Color)ColorConverter.ConvertFromString(color);
            var brush = new SolidColorBrush(value);
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            return UncheckedBrush;
        }
    }

    private async Task LoadLocalIconAsync(string key)
    {
        var icon = await Task.Run(() => LoadIcon(key)).ConfigureAwait(true);
        LocalIconCache[key] = icon;
        IconImage = icon;
    }

    private static ImageSource? LoadIcon(string key)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(
                $"pack://application:,,,/Assets/Services/{key}.png",
                UriKind.Absolute);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task LoadRemoteIconAsync(string url)
    {
        try
        {
            using var response = await IconHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
            {
                using var stream = new MemoryStream(bytes);
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = stream;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                IconImage = image;
            });
        }
        catch (Exception)
        {
            // Если миниатюра не загрузилась, останется буква.
        }
    }
}
