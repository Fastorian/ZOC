using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Zoc.App.Services;

namespace Zoc.App.Controls;

public sealed partial class AppBackgroundView
{
    private static readonly double[] OrbitAngles = [-24, 20, -6, 34];
    private static readonly double[] OrbitScales = [0.24, 0.32, 0.40, 0.48];

    private readonly List<SceneAnimation> _sceneAnimations = new();
    private readonly List<Action<bool>> _staticPoseAppliers = new();
    private readonly List<WaveStopBinding> _waveStopBindings = new();

    private string _sceneTemplate = string.Empty;
    private double _sceneWidth = -1;
    private double _sceneHeight = -1;
    private bool _sceneBuilt;
    private bool _scenePreview;
    private bool _sceneAnimationsRunning;

    private readonly record struct SceneAnimation(
        IAnimatable Target,
        DependencyProperty Property,
        AnimationTimeline Animation);

    private readonly record struct WaveStopBinding(
        GradientStop Stop,
        int Role,
        double Alpha);

    private static string NormalizeAnimatedTemplate(string? template) =>
        AppBackgroundTemplates.IsAnimatedKey(template)
            ? template!.Trim().ToLowerInvariant()
            : "aurora";

    private bool _rebuildingScene;

    /// <summary>
    /// WPF-сцена (превью и fallback) запекает цвета в замороженные DrawingImage,
    /// поэтому при смене палитры её нужно пересобрать. В GPU-режиме цвета
    /// интерполирует шейдер и сцена не используется.
    /// </summary>
    private void ApplySceneColors()
    {
        if (_rebuildingScene
            || !_sceneBuilt
            || _gpuActive
            || _transitionActive
            || AppBackgroundTemplates.NormalizeMode(Mode) != AppBackgroundTemplates.ModeAnimated)
        {
            return;
        }

        _rebuildingScene = true;
        try
        {
            EnsureAnimatedScene(force: true);
        }
        finally
        {
            _rebuildingScene = false;
        }

        if (!IsPreview)
        {
            UpdatePlaybackState();
        }
    }

    private static RadialGradientBrush CreateBakedFrozenGlow(Color color)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5,
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
        };
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 1.0), 0.0));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.44), 0.42));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.0), 1.0));
        brush.Freeze();
        return brush;
    }

    private void AddAnimation(IAnimatable target, DependencyProperty property, AnimationTimeline animation)
    {
        Timeline.SetDesiredFrameRate(animation, IsPreview ? 24 : 30);
        _sceneAnimations.Add(new SceneAnimation(target, property, animation));
    }

    private void ApplyStaticPose(bool staticPose)
    {
        foreach (var apply in _staticPoseAppliers)
        {
            apply(staticPose);
        }
    }

    private void StartSceneAnimations()
    {
        if (IsPreview || _sceneAnimationsRunning || _sceneAnimations.Count == 0)
        {
            return;
        }

        ApplyStaticPose(false);
        foreach (var item in _sceneAnimations)
        {
            item.Target.BeginAnimation(item.Property, item.Animation, HandoffBehavior.SnapshotAndReplace);
        }

        _sceneAnimationsRunning = true;
    }

    private void StopSceneAnimations()
    {
        if (_sceneAnimationsRunning)
        {
            foreach (var item in _sceneAnimations)
            {
                item.Target.BeginAnimation(item.Property, null);
            }

            _sceneAnimationsRunning = false;
        }

        ApplyStaticPose(true);
    }

    private void EnsureAnimatedScene(bool force)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 1 || h <= 1)
        {
            return;
        }

        var template = NormalizeAnimatedTemplate(Template);
        if (!force
            && _sceneBuilt
            && _scenePreview == IsPreview
            && string.Equals(_sceneTemplate, template, StringComparison.Ordinal)
            && Math.Abs(_sceneWidth - w) < 1
            && Math.Abs(_sceneHeight - h) < 1)
        {
            return;
        }

        StopSceneAnimations();
        _sceneCanvas.Children.Clear();
        _sceneAnimations.Clear();
        _staticPoseAppliers.Clear();
        _waveStopBindings.Clear();

        _sceneBuilt = true;
        _scenePreview = IsPreview;
        _sceneTemplate = template;
        _sceneWidth = w;
        _sceneHeight = h;
        _sceneCanvas.Width = w;
        _sceneCanvas.Height = h;

        _baseTintPrimary = 0.055;
        _baseTintSecondary = 0.085;

        switch (template)
        {
            case "particles":
                BuildParticlesScene(w, h);
                break;
            case "flow":
                BuildFlowScene(w, h);
                break;
            case "orbit":
                BuildOrbitScene(w, h);
                break;
            default:
                BuildAuroraScene(w, h);
                break;
        }

        ApplyShownColors();
    }

    private static BitmapCache CreateSceneCache(double extent)
    {
        var scale = extent >= 2200 ? 0.4 : extent >= 1100 ? 0.55 : 1.0;
        return new BitmapCache { RenderAtScale = scale };
    }

    // ------------------------------------------------------------------
    // Аврора, Поток, Частицы: один кэшированный слой-панорама.
    // Сцена рисуется на полосе шириной 2w и бесшовно сдвигается на w
    // (плюс лёгкое покачивание по вертикали) — на кадр приходится всего
    // одна анимированная трансформация кэшированного слоя.
    // ------------------------------------------------------------------

    private void BuildAuroraScene(double w, double h)
    {
        var drawing = new DrawingGroup();
        var max = Math.Max(w, h);
        AddBakedGlow(drawing, 0, w * 0.28, h * 0.34, max * 0.68, 0.42, w);
        AddBakedGlow(drawing, 1, w * 0.74, h * 0.60, max * 0.60, 0.34, w);
        AddBakedGlow(drawing, 2, w * 0.52, h * 0.16, max * 0.46, 0.28, w);
        AddBakedWaveLayers(drawing, w, h, startY: 0.13, stepY: 0.17, count: 3, amplitude: 0.075, topAlpha: 0.17);
        AddDriftingImage(drawing, w, h, periodSeconds: 56, bobSeconds: 17, bobAmplitude: h * 0.018);
    }

    private void BuildFlowScene(double w, double h)
    {
        var drawing = new DrawingGroup();
        var max = Math.Max(w, h);
        AddBakedGlow(drawing, 0, w * 0.20, h * 0.30, max * 0.60, 0.32, w);
        AddBakedGlow(drawing, 1, w * 0.80, h * 0.70, max * 0.60, 0.28, w);
        AddBakedWaveLayers(drawing, w, h, startY: 0.35, stepY: 0.135, count: 4, amplitude: 0.060, topAlpha: 0.25);
        AddDriftingImage(drawing, w, h, periodSeconds: 38, bobSeconds: 15, bobAmplitude: h * 0.014);
    }

    private void BuildParticlesScene(double w, double h)
    {
        var drawing = new DrawingGroup();
        var max = Math.Max(w, h);
        AddBakedGlow(drawing, 0, w * 0.30, h * 0.36, max * 0.62, 0.26, w);
        AddBakedGlow(drawing, 1, w * 0.76, h * 0.64, max * 0.56, 0.22, w);

        var scale = Math.Max(0.55, Math.Min(w, h) / 720.0);
        var count = IsPreview ? 16 : 34;
        var random = new Random(0x5A4F43 + (IsPreview ? 7 : 0));
        var particleGlows = new[]
        {
            CreateBakedFrozenGlow(_shownAccent),
            CreateBakedFrozenGlow(_shownSecondary),
            CreateBakedFrozenGlow(_shownTertiary),
        };
        for (var i = 0; i < count; i++)
        {
            var cx = random.NextDouble() * w;
            var cy = (0.04 + random.NextDouble() * 0.92) * h;
            var radius = (1.1 + Math.Pow(random.NextDouble(), 1.8) * 4.2) * scale;
            var alpha = 0.22 + random.NextDouble() * 0.45;
            var role = random.Next(3);

            for (var copy = 0; copy < 2; copy++)
            {
                var group = new DrawingGroup { Opacity = alpha };
                group.Children.Add(new GeometryDrawing(
                    particleGlows[role],
                    null,
                    new EllipseGeometry(new Point(cx + copy * w, cy), radius, radius)));
                drawing.Children.Add(group);
            }
        }

        AddDriftingImage(drawing, w, h, periodSeconds: 64, bobSeconds: 19, bobAmplitude: h * 0.015);
    }

    private void AddBakedGlow(
        DrawingGroup target,
        int role,
        double centerX,
        double centerY,
        double size,
        double opacity,
        double w)
    {
        var glowBrush = CreateBakedFrozenGlow(RoleColor(role, _shownAccent, _shownSecondary, _shownTertiary));
        for (var copy = 0; copy < 2; copy++)
        {
            var group = new DrawingGroup { Opacity = opacity };
            group.Children.Add(new GeometryDrawing(
                glowBrush,
                null,
                new EllipseGeometry(new Point(centerX + copy * w, centerY), size / 2.0, size / 2.0)));
            target.Children.Add(group);
        }
    }

    private void AddBakedWaveLayers(
        DrawingGroup target,
        double w,
        double h,
        double startY,
        double stepY,
        int count,
        double amplitude,
        double topAlpha)
    {
        for (var layer = 0; layer < count; layer++)
        {
            var baseY = h * (startY + layer * stepY);
            var amp = h * amplitude * (1 - layer * 0.12);
            var phase = layer * 1.35;
            var geometry = BuildWaveGeometry(w, h, baseY, amp, layer, phase);
            // Собственная кисть, а не общая _outlineBrushes: DrawingImage ниже
            // замораживается вместе со всеми вложенными Freezable-объектами.
            var outlineBrush = new SolidColorBrush(
                AppBackgroundPalette.WithAlpha(
                    RoleColor(layer % 3, _shownAccent, _shownSecondary, _shownTertiary),
                    0.26));
            outlineBrush.Freeze();
            var outline = new Pen(outlineBrush, 1.2)
            {
                LineJoin = PenLineJoin.Round,
            };
            target.Children.Add(new GeometryDrawing(
                CreateWaveBrush(layer % 3, topAlpha, layer == 0),
                outline,
                geometry));
        }
    }

    private void AddDriftingImage(
        DrawingGroup drawing,
        double w,
        double h,
        double periodSeconds,
        double bobSeconds,
        double bobAmplitude)
    {
        var clip = new RectangleGeometry(new Rect(0, 0, 2.0 * w, h));
        clip.Freeze();
        var root = new DrawingGroup { ClipGeometry = clip };
        root.Children.Add(new GeometryDrawing(
            Brushes.Transparent,
            null,
            new RectangleGeometry(new Rect(0, 0, 2.0 * w, h))));
        root.Children.Add(drawing);
        root.Freeze();
        var frozenImage = new DrawingImage(root);
        frozenImage.Freeze();

        var image = new Image
        {
            Width = 2.0 * w,
            Height = h,
            Source = frozenImage,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false,
            CacheMode = CreateSceneCache(2.0 * w),
        };

        var transform = new TranslateTransform(0, 0);
        image.RenderTransform = transform;
        Canvas.SetLeft(image, 0);
        Canvas.SetTop(image, 0);
        _sceneCanvas.Children.Add(image);

        var drift = new DoubleAnimation(0, -w, TimeSpan.FromSeconds(Math.Max(8.0, periodSeconds)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        AddAnimation(transform, TranslateTransform.XProperty, drift);

        if (bobAmplitude > 0.5)
        {
            var bob = new DoubleAnimation(-bobAmplitude, bobAmplitude, TimeSpan.FromSeconds(Math.Max(6.0, bobSeconds)))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            AddAnimation(transform, TranslateTransform.YProperty, bob);
        }
    }

    private LinearGradientBrush CreateWaveBrush(int role, double topAlpha, bool firstLayer)
    {
        var startAlpha = topAlpha * (firstLayer ? 0.86 : 1.0);
        var color = RoleColor(role, _shownAccent, _shownSecondary, _shownTertiary);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };

        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, startAlpha), 0));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, startAlpha * 0.44), 0.36));
        brush.GradientStops.Add(new GradientStop(AppBackgroundPalette.WithAlpha(color, 0.015), 1));
        brush.Freeze();
        return brush;
    }

    private static StreamGeometry BuildWaveGeometry(
        double w,
        double h,
        double baseY,
        double amplitude,
        int layer,
        double phase)
    {
        const double twoPi = Math.PI * 2.0;
        var samples = Math.Clamp((int)Math.Ceiling(2.0 * w / 24.0), 56, 160);
        var geometry = new StreamGeometry();

        using (var ctx = geometry.Open())
        {
            for (var i = 0; i <= samples; i++)
            {
                var x = 2.0 * w * i / samples;
                var t = twoPi * x / w;
                var y = baseY + amplitude * (
                    0.62 * Math.Sin(t + phase + layer * 0.55)
                    + 0.27 * Math.Sin(2.0 * t - phase * 0.6 + layer * 0.9)
                    + 0.11 * Math.Sin(3.0 * t + phase * 0.35 + layer * 0.5));
                var point = new Point(x, y);
                if (i == 0)
                {
                    ctx.BeginFigure(point, isFilled: true, isClosed: true);
                }
                else
                {
                    ctx.LineTo(point, isStroked: true, isSmoothJoin: true);
                }
            }

            ctx.LineTo(new Point(2.0 * w, h + 8), isStroked: true, isSmoothJoin: false);
            ctx.LineTo(new Point(0, h + 8), isStroked: true, isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }

    // ------------------------------------------------------------------
    // Орбиты: статичные кольца и свечения + лёгкие точки на эллипсах
    // ------------------------------------------------------------------

    private void BuildOrbitScene(double w, double h)
    {
        var max = Math.Max(w, h);
        var minSide = Math.Min(w, h);
        var cx = w * 0.74;
        var cy = h * 0.56;

        AddGlow(0, max * 0.44, 0.30, cx, cy);
        AddGlow(1, max * 0.46, 0.20, w * 0.20, h * 0.80);

        for (var i = 0; i < OrbitScales.Length; i++)
        {
            var ax = max * OrbitScales[i];
            var ay = ax * (0.34 + i * 0.025);
            var angle0 = OrbitAngles[i];
            var role = i % 3;

            var group = new Canvas
            {
                Width = w,
                Height = h,
                IsHitTestVisible = false,
            };
            Canvas.SetLeft(group, 0);
            Canvas.SetTop(group, 0);
            var rotate = new RotateTransform(angle0, cx, cy);
            group.RenderTransform = rotate;

            var ringGeometry = new EllipseGeometry(new Point(cx, cy), ax, ay);
            ringGeometry.Freeze();
            var ring = new Path
            {
                Data = ringGeometry,
                Stroke = _outlineBrushes[role],
                StrokeThickness = 1.2,
                IsHitTestVisible = false,
            };
            group.Children.Add(ring);

            var core = Math.Max(1.8, minSide * (0.0075 - i * 0.0008));
            var halo = core * 7.5;
            var dot = new Grid
            {
                Width = halo,
                Height = halo,
                IsHitTestVisible = false,
            };
            dot.Children.Add(new Ellipse
            {
                Width = halo,
                Height = halo,
                Fill = _glowBrushes[role],
                Opacity = 0.62,
                IsHitTestVisible = false,
            });
            dot.Children.Add(new Ellipse
            {
                Width = core * 2,
                Height = core * 2,
                Fill = _solidBrushes[role],
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            });

            var periodSeconds = 18.0 + i * 3.2;
            var dotPath = BuildDotPath(
                new Point(cx - halo / 2.0, cy - halo / 2.0),
                ax,
                ay,
                i % 2 == 0 ? SweepDirection.Clockwise : SweepDirection.Counterclockwise);

            // Статичная поза (превью и режим уменьшенных анимаций): точки распределены по орбитам.
            var staticAngle = 0.9 + i * 1.7;
            var dotTransform = new TranslateTransform(
                cx + ax * Math.Cos(staticAngle) - halo / 2.0,
                cy + ay * Math.Sin(staticAngle) - halo / 2.0);
            dot.RenderTransform = dotTransform;
            Canvas.SetLeft(dot, 0);
            Canvas.SetTop(dot, 0);

            var phaseSeconds = i * 1.7 / (2.0 * Math.PI) * periodSeconds;
            var begin = TimeSpan.FromSeconds(-phaseSeconds);
            var xAnimation = new DoubleAnimationUsingPath
            {
                PathGeometry = dotPath,
                Source = PathAnimationSource.X,
                Duration = TimeSpan.FromSeconds(periodSeconds),
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = begin,
            };
            var yAnimation = new DoubleAnimationUsingPath
            {
                PathGeometry = dotPath,
                Source = PathAnimationSource.Y,
                Duration = TimeSpan.FromSeconds(periodSeconds),
                RepeatBehavior = RepeatBehavior.Forever,
                BeginTime = begin,
            };
            AddAnimation(dotTransform, TranslateTransform.XProperty, xAnimation);
            AddAnimation(dotTransform, TranslateTransform.YProperty, yAnimation);

            group.Children.Add(dot);
            _sceneCanvas.Children.Add(group);
        }
    }

    private void AddGlow(int role, double size, double opacity, double centerX, double centerY)
    {
        var ellipse = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = _glowBrushes[role],
            Opacity = opacity,
            IsHitTestVisible = false,
            CacheMode = CreateSceneCache(size),
        };

        Canvas.SetLeft(ellipse, centerX - size / 2.0);
        Canvas.SetTop(ellipse, centerY - size / 2.0);
        _sceneCanvas.Children.Add(ellipse);
    }

    private static PathGeometry BuildDotPath(Point center, double ax, double ay, SweepDirection sweep)
    {
        var start = new Point(center.X + ax, center.Y);
        var end = new Point(center.X - ax, center.Y);
        var figure = new PathFigure
        {
            StartPoint = start,
            IsClosed = true,
            IsFilled = false,
        };
        figure.Segments.Add(new ArcSegment(end, new Size(ax, ay), 0, false, sweep, true));
        figure.Segments.Add(new ArcSegment(start, new Size(ax, ay), 0, false, sweep, true));
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        geometry.Freeze();
        return geometry;
    }
}
