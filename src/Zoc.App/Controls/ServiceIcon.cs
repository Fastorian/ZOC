using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Zoc.App.Controls;

/// <summary>
/// Иконка сервиса (VK / Яндекс Музыка) для шапки и плееров. Использует фирменные
/// логотипы высокого разрешения с высококачественным масштабированием (Fant),
/// поэтому они остаются чёткими и узнаваемыми на любом размере.
/// </summary>
public sealed class ServiceIcon : FrameworkElement
{
    private static readonly Lazy<BitmapSource?> YandexBitmap = new(() => LoadBitmap("yandex"));
    private static readonly Brush VkBackground = Frozen(new SolidColorBrush(Color.FromRgb(0x00, 0x77, 0xFF)));
    private static readonly Brush YandexSun = Frozen(new SolidColorBrush(Color.FromRgb(0xFE, 0xD4, 0x2B)));
    private static readonly Pen VkGlyphPen = CreateRoundPen(Brushes.White, 2.3);
    private static readonly Pen VkFallbackPen = CreateRoundPen(Brushes.White, 2.35);
    private static readonly TranslateTransform VkGlyphShift = CreateFrozenShift(-0.25, 0);
    private static readonly Geometry VkGlyphV = FreezeGeometry("M 5.55,8.2 L 8.6,15.9 L 11.65,8.2");
    private static readonly Geometry VkGlyphI = FreezeGeometry("M 13.75,8.2 V 15.9");
    private static readonly Geometry VkGlyphK = FreezeGeometry("M 18.55,8.2 L 13.85,12.1 M 14.2,11.75 L 18.8,15.9");
    private static readonly Geometry VkFallbackV = FreezeGeometry("M 5.4,8.1 L 8.55,16 L 11.7,8.1");
    private static readonly Geometry VkFallbackI = FreezeGeometry("M 13.8,8.1 V 16");
    private static readonly Geometry VkFallbackK = FreezeGeometry("M 18.7,8.1 L 13.9,12.15 M 14.25,11.8 L 18.95,16");
    private static readonly Geometry YandexSunFallback = BuildYandexSunFallback();

    public static readonly DependencyProperty ServiceProperty = DependencyProperty.Register(
        nameof(Service),
        typeof(string),
        typeof(ServiceIcon),
        new FrameworkPropertyMetadata("vk", FrameworkPropertyMetadataOptions.AffectsRender));

    public ServiceIcon()
    {
        IsHitTestVisible = false;
        Focusable = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    /// <summary>Ключ сервиса: "vk" или "yandex" (также понимает путь к иконке).</summary>
    public string Service
    {
        get => (string)GetValue(ServiceProperty);
        set => SetValue(ServiceProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var service = Service ?? string.Empty;
        var isYandex = service.Contains("yandex", StringComparison.OrdinalIgnoreCase);
        if (!isYandex)
        {
            // VK рисуем вектором: фирменный синий скруглённый квадрат и белый монограммный знак.
            DrawVkVector(dc, width, height);
            return;
        }

        var bitmap = YandexBitmap.Value;
        if (bitmap is not null)
        {
            var side = Math.Min(width, height);
            var rect = new Rect((width - side) / 2.0, (height - side) / 2.0, side, side);
            dc.DrawImage(bitmap, rect);
            return;
        }

        DrawFallback(dc, width, height, isYandex: true);
    }

    private static void DrawVkVector(DrawingContext dc, double width, double height)
    {
        var size = Math.Min(width, height);
        var scale = size / 24.0;
        var offsetX = (width - size) / 2.0;
        var offsetY = (height - size) / 2.0;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, offsetX, offsetY));
        // Знак VK строго по центру квадрата 24×24, без оптического смещения.
        dc.DrawRoundedRectangle(VkBackground, null, new Rect(0, 0, 24, 24), 6.4, 6.4);
        dc.PushTransform(VkGlyphShift);
        dc.DrawGeometry(null, VkGlyphPen, VkGlyphV);
        dc.DrawGeometry(null, VkGlyphPen, VkGlyphI);
        dc.DrawGeometry(null, VkGlyphPen, VkGlyphK);
        dc.Pop();
        dc.Pop();
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static Pen CreateRoundPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return pen;
    }

    private static TranslateTransform CreateFrozenShift(double x, double y)
    {
        var transform = new TranslateTransform(x, y);
        transform.Freeze();
        return transform;
    }

    private static Geometry FreezeGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    private static Geometry BuildYandexSunFallback()
    {
        var sun = new StreamGeometry();
        using (var ctx = sun.Open())
        {
            var center = new Point(12, 12);
            for (var i = 0; i < 11; i++)
            {
                var angle = (i * 32.7 - 90) * Math.PI / 180.0;
                var tip = new Point(
                    center.X + Math.Cos(angle) * (i % 2 == 0 ? 10.5 : 7.5),
                    center.Y + Math.Sin(angle) * (i % 2 == 0 ? 10.5 : 7.5));
                if (i == 0)
                {
                    ctx.BeginFigure(tip, true, true);
                }
                else
                {
                    ctx.LineTo(tip, true, true);
                }

                var innerAngle = angle + 15 * Math.PI / 180.0;
                ctx.LineTo(new Point(
                    center.X + Math.Cos(innerAngle) * 3.2,
                    center.Y + Math.Sin(innerAngle) * 3.2), true, true);
            }
        }

        sun.Freeze();
        return sun;
    }

    private static BitmapSource? LoadBitmap(string name)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(
                "pack://application:,,,/ZOC;component/Assets/Services/" + name + ".png",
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

    private static void DrawFallback(DrawingContext dc, double width, double height, bool isYandex)
    {
        var size = Math.Min(width, height);
        var scale = size / 24.0;
        var offsetX = (width - 24.0 * scale) / 2.0;
        var offsetY = (height - 24.0 * scale) / 2.0;
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, offsetX, offsetY));
        if (isYandex)
        {
            dc.DrawRoundedRectangle(Brushes.Black, null, new Rect(0, 0, 24, 24), 5, 5);
            dc.DrawGeometry(YandexSun, null, YandexSunFallback);
        }
        else
        {
            dc.DrawRoundedRectangle(
                VkBackground,
                null,
                new Rect(0, 0, 24, 24),
                6,
                6);
            dc.DrawGeometry(null, VkFallbackPen, VkFallbackV);
            dc.DrawGeometry(null, VkFallbackPen, VkFallbackI);
            dc.DrawGeometry(null, VkFallbackPen, VkFallbackK);
        }

        dc.Pop();
    }
}
