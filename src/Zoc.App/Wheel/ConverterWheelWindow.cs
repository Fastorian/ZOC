using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Zoc.App.Native;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.Wheel;

using ShapePath = System.Windows.Shapes.Path;

/// <summary>
/// The live radial menu shown while a file is dragged. It never takes focus, follows the theme,
/// highlights the slice under the cursor, and executes the chosen action for the dragged files.
/// </summary>
public sealed class ConverterWheelWindow : Window
{
    private const double OuterRadius = 196;
    private const double InnerRadius = 80;
    private const double Rim = 9;
    private const double Gap = 6;
    private const double Corner = 11;
    private const double PopOut = 7;

    /// <summary>Room around the disc for its shadow.</summary>
    private const double Pad = 28;
    private const double Size = 2 * (OuterRadius + Rim + Pad);

    private static readonly ConverterWheelKind[] WheelOrder =
    [
        ConverterWheelKind.Convert,
        ConverterWheelKind.Tools,
        ConverterWheelKind.Actions,
    ];

    private readonly AppSettings _settings;
    private readonly Action<string, IReadOnlyList<string>> _execute;
    private readonly Canvas _canvas = new() { Width = Size, Height = Size };
    private readonly List<ShapePath> _slices = [];
    private readonly List<StackPanel> _labels = [];
    private readonly List<Canvas> _groups = [];
    private readonly Image _icon = new()
    {
        Width = 32,
        Height = 32,
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 4),
    };

    private readonly TextBlock _iconGlyph = new()
    {
        FontSize = Zoc.App.Services.ThemeService.ScaleFont(24),
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 6),
    };

    private readonly TextBlock _title = HubText(15, FontWeights.SemiBold);
    private readonly TextBlock _detail = HubText(11, FontWeights.Normal);
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal };
    private readonly Border _tabTrack = new()
    {
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(2),
        HorizontalAlignment = HorizontalAlignment.Center,
        Margin = new Thickness(0, 7, 0, 0),
    };

    private readonly StackPanel _hubContent = new() { Width = InnerRadius * 1.75 };

    private IReadOnlyList<string> _items = Array.Empty<string>();
    private IReadOnlyList<WheelSlice> _ops = Array.Empty<WheelSlice>();
    private ConverterWheelKind _wheel;
    private int _highlight = -1;
    private Win32.POINT _anchor;
    private Win32.POINT _openPoint;
    private bool _hasMoved;
    private bool _loading = true;
    private bool _finished;
    private DispatcherTimer? _closeTimer;
    private DispatcherTimer? _lifetimeTimer;

    public ConverterWheelWindow(
        ConverterWheelKind wheel,
        AppSettings settings,
        IReadOnlyList<string> items,
        Action<string, IReadOnlyList<string>> execute)
    {
        _wheel = wheel;
        _settings = settings;
        _items = items;
        _loading = items.Count == 0;
        _execute = execute;

        Title = "ZOC";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        AllowDrop = true;
        Width = Size;
        Height = Size;
        Left = -32000;
        Top = -32000;
        Opacity = 0;
        SetResourceReference(FontFamilyProperty, "AppFont");
        Focusable = false;
        Content = _canvas;
        _canvas.RenderTransformOrigin = new Point(0.5, 0.5);
        _canvas.RenderTransform = new ScaleTransform(0.9, 0.9);
        _iconGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "GlyphFont");
        _tabTrack.Child = _tabs;
        _hubContent.Children.Add(_icon);
        _hubContent.Children.Add(_iconGlyph);
        _hubContent.Children.Add(_title);
        _hubContent.Children.Add(_detail);
        _hubContent.Children.Add(_tabTrack);

        SourceInitialized += (_, _) =>
        {
            Win32.AddExStyle(Handle, Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE);
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(PositionAtAnchor);

        DragEnter += OnDragOver;
        DragOver += OnDragOver;
        DragLeave += (_, e) =>
        {
            SetHighlight(-1);
            e.Handled = true;
        };
        Drop += OnDrop;
        Closed += (_, _) =>
        {
            _closeTimer?.Stop();
            _lifetimeTimer?.Stop();
            ThemeService.ThemeChanged -= OnThemeChanged;
        };
        ThemeService.ThemeChanged += OnThemeChanged;

        LoadOperations();
        Build();
    }

    public ConverterWheelKind CurrentWheel => _wheel;

    public bool HasItems => _items.Count > 0;

    public bool IsFinished => _finished;

    private IntPtr Handle => new WindowInteropHelper(this).Handle;

    public void ShowAt(Win32.POINT screenPoint)
    {
        _anchor = screenPoint;
        _openPoint = screenPoint;
        _hasMoved = false;
        Show();
        PositionAtAnchor();
        _lifetimeTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(15),
            DispatcherPriority.Normal,
            (_, _) =>
            {
                _lifetimeTimer?.Stop();
                Finish();
            },
            Dispatcher);
        _lifetimeTimer.Start();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(150);
        if (!SystemParameters.ClientAreaAnimation)
        {
            Opacity = 1;
            var staticScale = (ScaleTransform)_canvas.RenderTransform;
            staticScale.ScaleX = 1;
            staticScale.ScaleY = 1;
            AnimateSlicesIn();
            UpdateCursor(screenPoint);
            return;
        }

        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease });
        var scale = (ScaleTransform)_canvas.RenderTransform;
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0.9, 1, duration) { EasingFunction = ease });
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new DoubleAnimation(0.9, 1, duration) { EasingFunction = ease });
        AnimateSlicesIn();
        UpdateCursor(screenPoint);
    }

    public void SwitchTo(ConverterWheelKind wheel)
    {
        if (_finished || wheel == _wheel)
        {
            return;
        }

        _wheel = wheel;
        LoadOperations();
        Build();
        AnimateSlicesIn();
    }

    /// <summary>Fills the wheel once the shell selection has been read.</summary>
    public void SetPaths(IReadOnlyList<string> paths)
    {
        if (_finished || paths.Count == 0)
        {
            return;
        }

        _loading = false;
        SetItems(paths);
        UpdateHubText();
    }

    /// <summary>Switches the empty hub from "reading" to "no selection".</summary>
    public void SetLoading(bool loading)
    {
        if (_finished)
        {
            return;
        }

        _loading = loading;
        UpdateHubText();
    }

    /// <summary>Updates the highlighted slice from a physical screen point.</summary>
    public void UpdateCursor(Win32.POINT point)
    {
        if (_finished)
        {
            return;
        }

        if (!_hasMoved)
        {
            if (Math.Abs(point.X - _openPoint.X) > 2 || Math.Abs(point.Y - _openPoint.Y) > 2)
            {
                _hasMoved = true;
            }
            else
            {
                SetHighlight(-1);
                return;
            }
        }

        if (!TryToCanvas(point, out var local))
        {
            SetHighlight(-1);
            return;
        }

        SetHighlight(HitTest(local, out _));
    }

    /// <summary>
    /// Finishes a drag gesture: if the cursor is over a slice, execute it. Returns true when the
    /// gesture was handled, false when the cursor was outside the wheel.
    /// </summary>
    public bool TryComplete(Win32.POINT point)
    {
        if (_finished)
        {
            return true;
        }

        if (!_hasMoved)
        {
            Finish();
            return true;
        }

        if (!TryToCanvas(point, out var local))
        {
            Finish();
            return false;
        }

        var index = HitTest(local, out var inHub);
        if (index >= 0 && index < _ops.Count)
        {
            var id = _ops[index].Id;
            var items = _items;
            _finished = true;
            _closeTimer?.Stop();
            _lifetimeTimer?.Stop();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Close();
                _execute(id, items);
            }));
            return true;
        }

        // Released in the hub or outside the ring: cancel.
        _ = inHub;
        Finish();
        return true;
    }

    public bool Contains(Win32.POINT point) => TryToCanvas(point, out _);

    /// <summary>The drag ended somewhere: close unless a drop lands on us.</summary>
    public void OnDragEnded()
    {
        if (_finished)
        {
            return;
        }

        _closeTimer ??= new DispatcherTimer(
            TimeSpan.FromMilliseconds(550),
            DispatcherPriority.Normal,
            (_, _) => Finish(),
            Dispatcher);
        _closeTimer.Start();
    }

    public void Finish()
    {
        if (_finished)
        {
            return;
        }

        _finished = true;
        _closeTimer?.Stop();
        _lifetimeTimer?.Stop();
        Close();
    }

    private void PositionAtAnchor()
    {
        if (_finished || !Win32.GetWindowRect(Handle, out var rect))
        {
            return;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var work = Win32.WorkAreaAt(_anchor);
        var x = Math.Clamp(_anchor.X - width / 2, work.Left, Math.Max(work.Left, work.Right - width));
        var y = Math.Clamp(_anchor.Y - height / 2, work.Top, Math.Max(work.Top, work.Bottom - height));
        Win32.SetWindowPos(
            Handle,
            new IntPtr(-1),
            x,
            y,
            0,
            0,
            Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private bool TryToCanvas(Win32.POINT screen, out Point local)
    {
        local = default;
        if (_finished || !Win32.GetWindowRect(Handle, out var rect))
        {
            return false;
        }

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        var scale = width / Size;
        local = new Point((screen.X - rect.Left) / scale, (screen.Y - rect.Top) / scale);
        return local.X >= 0 && local.Y >= 0 && local.X <= Size && local.Y <= Size;
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        if (_finished)
        {
            return;
        }

        Build();
        AnimateSlicesIn();
        SetHighlight(_highlight);
    }

    private void LoadOperations()
    {
        if (_items.Count == 0)
        {
            _ops = Array.Empty<WheelSlice>();
            _highlight = -1;
            return;
        }

        _ops = ConverterWheelContent.Build(_wheel, _items, _settings.Converter);
        _highlight = -1;
    }

    // ------------------------------------------------------------------ drag & drop

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (_finished)
        {
            return;
        }

        e.Handled = true;
        if (_items.Count == 0)
        {
            var paths = ReadPaths(e.Data);
            if (paths.Count > 0)
            {
                SetItems(paths);
            }
        }

        _closeTimer?.Stop();
        if (!_hasMoved)
        {
            SetHighlight(-1);
            e.Effects = DragDropEffects.None;
            return;
        }

        var index = HitTest(e.GetPosition(_canvas), out _);
        SetHighlight(index);
        e.Effects = index >= 0 ? SafeEffect(e.AllowedEffects) : DragDropEffects.None;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (_finished)
        {
            return;
        }

        e.Handled = true;
        if (!_hasMoved)
        {
            e.Effects = DragDropEffects.None;
            Finish();
            return;
        }

        var paths = ReadPaths(e.Data);
        if (_items.Count == 0 && paths.Count > 0)
        {
            SetItems(paths);
        }

        var index = HitTest(e.GetPosition(_canvas), out _);
        if (index >= 0 && index < _ops.Count)
        {
            var id = _ops[index].Id;
            var items = _items;
            e.Effects = SafeEffect(e.AllowedEffects);
            _finished = true;
            _closeTimer?.Stop();
            _lifetimeTimer?.Stop();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Close();
                _execute(id, items);
            }));
            return;
        }

        e.Effects = DragDropEffects.None;
        Finish();
    }

    private static DragDropEffects SafeEffect(DragDropEffects allowed) =>
        (allowed & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
        : (allowed & DragDropEffects.Link) != 0 ? DragDropEffects.Link
        : DragDropEffects.None;

    private static IReadOnlyList<string> ReadPaths(IDataObject data)
    {
        try
        {
            if (data.GetDataPresent(DataFormats.FileDrop)
                && data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                return paths.Where(path => File.Exists(path) || Directory.Exists(path)).ToList();
            }
        }
        catch (Exception)
        {
            // Some drag sources throw while the data object is being read.
        }

        return Array.Empty<string>();
    }

    private void SetItems(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0
            || (paths.Count == _items.Count
                && paths.SequenceEqual(_items, StringComparer.OrdinalIgnoreCase)))
        {
            return;
        }

        _items = paths;
        _loading = false;
        LoadOperations();
        Build();
        AnimateSlicesIn();
    }

    // ------------------------------------------------------------------ geometry

    private static Point Polar(double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180;
        return new Point(
            Size / 2 + radius * Math.Sin(rad),
            Size / 2 - radius * Math.Cos(rad));
    }

    private static double Deg(double radians) => radians * 180 / Math.PI;

    private int HitTest(Point p, out bool inHub)
    {
        var dx = p.X - Size / 2;
        var dy = p.Y - Size / 2;
        var r = Math.Sqrt(dx * dx + dy * dy);
        inHub = r < InnerRadius;
        if (inHub || r > OuterRadius || _ops.Count == 0)
        {
            return -1;
        }

        var angle = (Math.Atan2(dx, -dy) * 180 / Math.PI + 360) % 360;
        var step = 360.0 / _ops.Count;
        return (int)(((angle + step / 2) % 360) / step) % _ops.Count;
    }

    /// <summary>
    /// A ring segment between angles <paramref name="a0"/> and <paramref name="a1"/> with a constant-width gap
    /// to its neighbours and rounded corners.
    /// </summary>
    private static Geometry Sector(double a0, double a1)
    {
        double Edge(double r, double a, int side) => a + side * Deg(Math.Asin(Gap / 2 / r));

        var outerStart = Edge(OuterRadius, a0, 1);
        var outerEnd = Edge(OuterRadius, a1, -1);
        var innerStart = Edge(InnerRadius, a0, 1);
        var innerEnd = Edge(InnerRadius, a1, -1);
        var cOut = Math.Min(Corner, Rad(outerEnd - outerStart) * OuterRadius * 0.45);
        var cIn = Math.Min(Corner * 0.7, Rad(innerEnd - innerStart) * InnerRadius * 0.45);
        var dOut = Deg(cOut / OuterRadius);
        var dIn = Deg(cIn / InnerRadius);

        var start = Polar(OuterRadius, outerStart + dOut);
        var figure = new PathFigure { StartPoint = start, IsClosed = true, IsFilled = true };
        figure.Segments.Add(new ArcSegment(
            Polar(OuterRadius, outerEnd - dOut),
            new System.Windows.Size(OuterRadius, OuterRadius),
            0,
            outerEnd - outerStart - 2 * dOut > 180,
            SweepDirection.Clockwise,
            true));
        figure.Segments.Add(new QuadraticBezierSegment(
            Polar(OuterRadius, outerEnd),
            Polar(OuterRadius - cOut, Edge(OuterRadius - cOut, a1, -1)),
            true));
        figure.Segments.Add(new LineSegment(
            Polar(InnerRadius + cIn, Edge(InnerRadius + cIn, a1, -1)),
            true));
        figure.Segments.Add(new QuadraticBezierSegment(
            Polar(InnerRadius, innerEnd),
            Polar(InnerRadius, innerEnd - dIn),
            true));
        figure.Segments.Add(new ArcSegment(
            Polar(InnerRadius, innerStart + dIn),
            new System.Windows.Size(InnerRadius, InnerRadius),
            0,
            innerEnd - innerStart - 2 * dIn > 180,
            SweepDirection.Counterclockwise,
            true));
        figure.Segments.Add(new QuadraticBezierSegment(
            Polar(InnerRadius, innerStart),
            Polar(InnerRadius + cIn, Edge(InnerRadius + cIn, a0, 1)),
            true));
        figure.Segments.Add(new LineSegment(
            Polar(OuterRadius - cOut, Edge(OuterRadius - cOut, a0, 1)),
            true));
        figure.Segments.Add(new QuadraticBezierSegment(
            Polar(OuterRadius, outerStart),
            start,
            true));
        var geometry = new PathGeometry([figure]);
        geometry.Freeze();
        return geometry;

        static double Rad(double degrees) => degrees * Math.PI / 180;
    }

    private static Geometry Ring()
    {
        var center = new Point(Size / 2, Size / 2);
        var ring = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new EllipseGeometry(center, OuterRadius, OuterRadius),
            new EllipseGeometry(center, InnerRadius, InnerRadius));
        ring.Freeze();
        return ring;
    }

    // ------------------------------------------------------------------ visuals

    private static TextBlock HubText(double size, FontWeight weight) => new()
    {
        FontSize = Zoc.App.Services.ThemeService.ScaleFont(size),
        FontWeight = weight,
        TextAlignment = TextAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        HorizontalAlignment = HorizontalAlignment.Center,
        MaxWidth = InnerRadius * 1.6,
    };

    private void Build()
    {
        _canvas.Children.Clear();
        _slices.Clear();
        _labels.Clear();
        _groups.Clear();

        var card = Brush("CardBrush", Color.FromRgb(0x1E, 0x1B, 0x22));
        var sliceBrush = Brush("TileBrush", Color.FromRgb(0x25, 0x22, 0x2B));
        var line = Brush("LineBrush", Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        var accent = Brush("AccentBrush", Color.FromRgb(0xE0, 0x70, 0x5B));
        var accentSoft = Brush("AccentSoftBrush", Color.FromRgb(0x5A, 0x14, 0x20));
        var text = Brush("TextBrush", Colors.White);
        var muted = Brush("MutedBrush", Color.FromRgb(0xA8, 0xA0, 0xB0));

        var disc = OuterRadius + Rim;
        var backdrop = new Ellipse
        {
            Width = 2 * disc,
            Height = 2 * disc,
            Fill = card,
            Stroke = line,
            StrokeThickness = 1,
            Effect = Shadow(24, 0.42),
        };
        Canvas.SetLeft(backdrop, Pad);
        Canvas.SetTop(backdrop, Pad);
        _canvas.Children.Add(backdrop);

        var n = _ops.Count;
        var step = n == 0 ? 360 : 360.0 / n;
        var labelRadius = InnerRadius + (OuterRadius - InnerRadius) * 0.54;
        var labelWidth = n <= 2
            ? 120
            : Math.Clamp(2 * labelRadius * Math.Sin(step / 2 * Math.PI / 180) * 0.84, 48, 110);

        for (var i = 0; i < n; i++)
        {
            var op = _ops[i];
            var a0 = i * step - step / 2;
            var fill = op.IsFavorite ? accentSoft : sliceBrush;
            var path = new ShapePath
            {
                Data = n == 1 ? Ring() : Sector(a0, a0 + step),
                Fill = fill,
                Stroke = op.IsFavorite ? accent : line,
                StrokeThickness = op.IsFavorite ? 1.4 : 1,
            };

            var label = SliceLabel(
                op,
                ThemeContrast.Text(text, fill),
                ThemeContrast.Muted(muted, fill));
            var fit = new Viewbox
            {
                Child = label,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                MaxWidth = labelWidth,
                MaxHeight = (OuterRadius - InnerRadius) * 0.82,
                IsHitTestVisible = false,
            };
            var mid = n == 1
                ? new Point(Size / 2, Size / 2 - labelRadius)
                : Polar(labelRadius, i * step);
            fit.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(fit, mid.X - fit.DesiredSize.Width / 2);
            Canvas.SetTop(fit, mid.Y - fit.DesiredSize.Height / 2);

            var group = new Canvas { Width = Size, Height = Size };
            var transforms = new TransformGroup();
            transforms.Children.Add(new ScaleTransform(1, 1, Size / 2, Size / 2));
            transforms.Children.Add(new TranslateTransform());
            group.RenderTransform = transforms;
            group.Children.Add(path);
            group.Children.Add(fit);
            _slices.Add(path);
            _labels.Add(label);
            _groups.Add(group);
            _canvas.Children.Add(group);
        }

        var hubSize = 2 * (InnerRadius - 6);
        var hub = new Ellipse
        {
            Width = hubSize,
            Height = hubSize,
            Fill = card,
            Stroke = line,
            StrokeThickness = 1,
            Effect = Shadow(14, 0.35),
        };
        Canvas.SetLeft(hub, Size / 2 - hubSize / 2);
        Canvas.SetTop(hub, Size / 2 - hubSize / 2);
        _canvas.Children.Add(hub);

        BuildHub(text, muted, accent);
        _hubContent.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetLeft(_hubContent, Size / 2 - _hubContent.Width / 2);
        Canvas.SetTop(_hubContent, Size / 2 - _hubContent.DesiredSize.Height / 2);
        _canvas.Children.Add(_hubContent);

        var keep = _highlight;
        _highlight = -1;
        SetHighlight(keep >= 0 && keep < _ops.Count ? keep : -1);
    }

    private static StackPanel SliceLabel(WheelSlice op, Brush text, Brush muted)
    {
        var panel = new StackPanel
        {
            MaxWidth = 96,
            IsHitTestVisible = false,
        };
        var isFormat = op.IsFormat && op.Label.Length <= 6;
        if (!isFormat)
        {
            var glyph = new TextBlock
            {
                Text = string.IsNullOrEmpty(op.Glyph) ? "\uE8B7" : op.Glyph,
                FontSize = Zoc.App.Services.ThemeService.ScaleFont(20),
                Foreground = text,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 5),
            };
            glyph.SetResourceReference(TextBlock.FontFamilyProperty, "GlyphFont");
            panel.Children.Add(glyph);
        }

        var label = new TextBlock
        {
            Text = op.Label,
            FontSize = Zoc.App.Services.ThemeService.ScaleFont(isFormat ? 19 : 13),
            FontWeight = FontWeights.SemiBold,
            Foreground = text,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        panel.Children.Add(label);
        if (!string.IsNullOrEmpty(op.Subtitle))
        {
            panel.Children.Add(new TextBlock
            {
                Text = op.Subtitle,
                Tag = "subtitle",
                FontSize = Zoc.App.Services.ThemeService.ScaleFont(10.5),
                Foreground = muted,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0),
            });
        }

        return panel;
    }

    private void BuildHub(Brush text, Brush muted, Brush accent)
    {
        var card = Brush("CardBrush", Color.FromRgb(0x1E, 0x1B, 0x22));
        _title.Foreground = ThemeContrast.Text(text, card);
        _detail.Foreground = ThemeContrast.Muted(muted, card);
        _tabTrack.Background = Brush("SoftBrush", Color.FromRgb(0x2A, 0x26, 0x30));

        if (_items.Count > 0)
        {
            _icon.Source = FileIconLoader.Get(_items[0]);
            if (_icon.Source is not null)
            {
                _icon.Visibility = Visibility.Visible;
                _iconGlyph.Visibility = Visibility.Collapsed;
            }
            else
            {
                _icon.Visibility = Visibility.Collapsed;
                _iconGlyph.Text = "\uE8B5";
                _iconGlyph.Foreground = accent;
                _iconGlyph.Visibility = Visibility.Visible;
            }
        }
        else
        {
            _icon.Visibility = Visibility.Collapsed;
            _iconGlyph.Text = "\uE8B5";
            _iconGlyph.Foreground = accent;
            _iconGlyph.Visibility = Visibility.Visible;
        }

        _tabs.Children.Clear();
        foreach (var wheel in WheelOrder)
        {
            var key = KeyFor(wheel);
            if (key == "none" && wheel != _wheel)
            {
                continue;
            }

            var active = wheel == _wheel;
            var tab = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5, 1, 5, 2),
                Background = active ? accent : Brushes.Transparent,
                Child = new TextBlock
                {
                    Text = key == "none" ? WheelName(wheel) : KeyLabel(key),
                    FontSize = Zoc.App.Services.ThemeService.ScaleFont(9.5),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = active ? Brush("OnAccentBrush", Colors.White) : muted,
                },
            };
            _tabs.Children.Add(tab);
        }

        UpdateHubText();
    }

    private void SetHighlight(int index)
    {
        if (index == _highlight)
        {
            return;
        }

        if (_highlight >= 0 && _highlight < _slices.Count)
        {
            Paint(_highlight, false);
        }

        _highlight = index;
        if (_highlight >= 0 && _highlight < _slices.Count)
        {
            Paint(_highlight, true);
        }

        UpdateHubText();
    }

    private void Paint(int index, bool on)
    {
        if (index < 0 || index >= _slices.Count || index >= _ops.Count)
        {
            return;
        }

        var slice = _slices[index];
        var accent = Brush("AccentBrush", Color.FromRgb(0xE0, 0x70, 0x5B));
        var accentSoft = Brush("AccentSoftBrush", Color.FromRgb(0x5A, 0x14, 0x20));
        var line = Brush("LineBrush", Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF));
        var text = Brush("TextBrush", Colors.White);
        var muted = Brush("MutedBrush", Color.FromRgb(0xA8, 0xA0, 0xB0));

        var favorite = _ops[index].IsFavorite;
        var fill = on ? accent : favorite
            ? accentSoft
            : Brush("TileBrush", Color.FromRgb(0x25, 0x22, 0x2B));
        slice.Fill = fill;
        slice.Stroke = on ? accent : favorite ? accent : line;
        slice.StrokeThickness = on || favorite ? 1.4 : 1;
        slice.Effect = on ? Glow(accent) : null;

        var labelText = on
            ? ThemeContrast.Text(Brush("OnAccentBrush", Colors.White), fill)
            : ThemeContrast.Text(text, fill);
        var labelMuted = on
            ? ThemeContrast.Muted(Brush("OnAccentBrush", Colors.White), fill)
            : ThemeContrast.Muted(muted, fill);
        foreach (var child in _labels[index].Children.OfType<TextBlock>())
        {
            var subtitle = Equals(child.Tag, "subtitle");
            child.Foreground = subtitle ? labelMuted : labelText;
            child.Opacity = 1;
        }

        var n = _ops.Count;
        var angle = n <= 1 ? 0 : index * 360.0 / n * Math.PI / 180;
        var distance = on && n > 1 ? PopOut : 0;
        var move = (TranslateTransform)((TransformGroup)_groups[index].RenderTransform).Children[1];
        var duration = TimeSpan.FromMilliseconds(130);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (IsVisible && SystemParameters.ClientAreaAnimation)
        {
            move.BeginAnimation(
                TranslateTransform.XProperty,
                new DoubleAnimation(distance * Math.Sin(angle), duration) { EasingFunction = ease });
            move.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(-distance * Math.Cos(angle), duration) { EasingFunction = ease });
        }
        else
        {
            move.X = distance * Math.Sin(angle);
            move.Y = -distance * Math.Cos(angle);
        }
    }

    private void UpdateHubText()
    {
        if (_highlight >= 0 && _highlight < _ops.Count)
        {
            var op = _ops[_highlight];
            _title.Text = op.Label;
            _detail.Text = string.IsNullOrEmpty(op.Subtitle) ? DescribeItems() : op.Subtitle;
            return;
        }

        _title.Text = WheelName(_wheel);
        if (_items.Count == 0)
        {
            _detail.Text = _loading ? "Читаю файл…" : "Файл не выбран";
        }
        else if (_ops.Count == 0)
        {
            _detail.Text = "Нет действий для этого файла";
        }
        else
        {
            _detail.Text = DescribeItems();
        }
    }

    private string DescribeItems()
    {
        if (_items.Count == 0)
        {
            return string.Empty;
        }

        if (_items.Count > 1)
        {
            return $"{_items.Count} файлов";
        }

        var path = _items[0].TrimEnd('\\', '/');
        var name = System.IO.Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private string KeyFor(ConverterWheelKind wheel) => wheel switch
    {
        ConverterWheelKind.Convert => _settings.Converter.ConvertKey,
        ConverterWheelKind.Tools => _settings.Converter.ToolsKey,
        _ => _settings.Converter.ActionsKey,
    };

    public static string WheelName(ConverterWheelKind wheel) => wheel switch
    {
        ConverterWheelKind.Convert => "Конвертация",
        ConverterWheelKind.Tools => "Инструменты",
        _ => "Действия",
    };

    private static string KeyLabel(string key) => key switch
    {
        "Shift" => "Shift",
        "Ctrl" => "Ctrl",
        "Alt" => "Alt",
        "none" => "—",
        _ => key,
    };

    private static DropShadowEffect Shadow(double blur, double opacity) => new()
    {
        BlurRadius = blur,
        ShadowDepth = 0,
        Opacity = opacity,
        Color = Colors.Black,
    };

    private static DropShadowEffect? Glow(Brush accent)
    {
        if (accent is not SolidColorBrush solid)
        {
            return null;
        }

        return new DropShadowEffect
        {
            BlurRadius = 18,
            ShadowDepth = 0,
            Opacity = 0.55,
            Color = solid.Color,
        };
    }

    private static Brush Brush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush brush)
        {
            return brush;
        }

        var created = new SolidColorBrush(fallback);
        created.Freeze();
        return created;
    }

    /// <summary>Slices grow out of the centre one after another.</summary>
    private void AnimateSlicesIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (!SystemParameters.ClientAreaAnimation)
        {
            foreach (var group in _groups)
            {
                group.Opacity = 1;
                var transform = (ScaleTransform)((TransformGroup)group.RenderTransform).Children[0];
                transform.ScaleX = 1;
                transform.ScaleY = 1;
            }

            return;
        }

        for (var i = 0; i < _groups.Count; i++)
        {
            var delay = TimeSpan.FromMilliseconds(14 * i);
            var duration = TimeSpan.FromMilliseconds(175);
            var scale = (ScaleTransform)((TransformGroup)_groups[i].RenderTransform).Children[0];
            _groups[i].Opacity = 0;
            scale.ScaleX = 0.82;
            scale.ScaleY = 0.82;
            _groups[i].BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, duration) { BeginTime = delay, EasingFunction = ease });
            scale.BeginAnimation(
                ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.82, 1, duration) { BeginTime = delay, EasingFunction = ease });
            scale.BeginAnimation(
                ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.82, 1, duration) { BeginTime = delay, EasingFunction = ease });
        }
    }
}
