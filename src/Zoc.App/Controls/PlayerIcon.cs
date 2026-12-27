using System;
using System.Windows;
using System.Windows.Media;

namespace Zoc.App.Controls;

public enum PlayerIconKind
{
    Shuffle,
    Previous,
    Next,
    PlayPause,
    Repeat,
    Heart,
    PlaylistAdd,
    Speed,
    Download,
    Video,
    Mic,
    Brightness,
    Eye,
    EyeOff,
    MusicNote,
    Photo,
    Star,
    Folder,
    Settings,
    Close,
    Minimize,
    Maximize,
    Restore,
}

/// <summary>
/// Тонкие контурные иконки управления плеером. Рисуются векторно,
/// чтобы одинаково выглядеть на всех поверхностях и в любом масштабе.
/// </summary>
public sealed class PlayerIcon : FrameworkElement
{
    // Две зеркальные S-образные стрелки, пересекающиеся в центре (24×24).
    private static readonly Geometry ShuffleGeometry = Freeze(Geometry.Parse(
        "M 3.5,7 H 6.5 C 9.5,7 10.5,17 13.5,17 H 20.5 M 17.5,14 L 20.5,17 L 17.5,20 " +
        "M 3.5,17 H 6.5 C 9.5,17 10.5,7 13.5,7 H 20.5 M 17.5,4 L 20.5,7 L 17.5,10"));

    private static readonly Geometry PreviousGeometry = Freeze(Geometry.Parse(
        "M 4.5,3.5 V 20.5 M 20,3.5 L 8,12 L 20,20.5 Z"));

    private static readonly Geometry NextGeometry = Freeze(Geometry.Parse(
        "M 19.5,3.5 V 20.5 M 4,3.5 L 16,12 L 4,20.5 Z"));

    private static readonly Geometry PlayGeometry = Freeze(Geometry.Parse(
        "M 4.5,3 L 20.5,12 L 4.5,21 Z"));

    private static readonly Geometry PauseGeometry = Freeze(Geometry.Parse(
        "M 5,2.5 H 7 A 2.3,2.3 0 0 1 9.3,4.8 V 19.2 A 2.3,2.3 0 0 1 7,21.5 H 5 " +
        "A 2.3,2.3 0 0 1 2.7,19.2 V 4.8 A 2.3,2.3 0 0 1 5,2.5 Z " +
        "M 19,2.5 H 17 A 2.3,2.3 0 0 0 14.7,4.8 V 19.2 A 2.3,2.3 0 0 0 17,21.5 H 19 " +
        "A 2.3,2.3 0 0 0 21.3,19.2 V 4.8 A 2.3,2.3 0 0 0 19,2.5 Z"));

    // Две одинаковые дуги по кругу r=8.5 с симметричными стрелками (поворот на 180°).
    private static readonly Geometry RepeatGeometry = Freeze(Geometry.Parse(
        "M 19.99,14.91 A 8.5,8.5 0 0 1 4.01,14.91 M 3.18,18 L 4.01,14.91 L 6.63,16.75 " +
        "M 4.01,9.09 A 8.5,8.5 0 0 1 19.99,9.09 M 20.82,6 L 19.99,9.09 L 17.37,7.25"));

    // Сердце: крупнее и полнее прежнего, ровно по центру 24×24 (3..21 по обеим осям).
    private static readonly Geometry HeartGeometry = Freeze(Geometry.Parse(
        "M 12,20.8 C 11.4,20.3 3,15.1 3,8.9 C 3,5.8 5.4,3.5 8.4,3.5 " +
        "C 10.1,3.5 11.3,4.4 12,5.6 C 12.7,4.4 13.9,3.5 15.6,3.5 " +
        "C 18.6,3.5 21,5.8 21,8.9 C 21,15.1 12.6,20.3 12,20.8 Z"));

    // Плейлист с плюсом: три строки слева и крупный плюс справа, центр (12,12).
    private static readonly Geometry PlaylistAddGeometry = Freeze(Geometry.Parse(
        "M 2.5,6 H 13.5 M 2.5,11 H 11 M 2.5,16 H 8.5 " +
        "M 17,9.5 V 18.5 M 12.5,14 H 21.5"));

    // Скачивание: стрелка вниз в скруглённый лоток, центр (12,12).
    private static readonly Geometry DownloadGeometry = Freeze(Geometry.Parse(
        "M 12,3.5 V 14.5 M 7.5,10 L 12,14.5 L 16.5,10 " +
        "M 4.5,16.5 V 18.5 A 2,2 0 0 0 6.5,20.5 H 17.5 A 2,2 0 0 0 19.5,18.5 V 16.5"));

    // Спидометр: дуга 220° (центр 12,14.5; r=8.2) и стрелка из центра вверх-вправо.
    private static readonly Geometry SpeedGeometry = Freeze(Geometry.Parse(
        "M 4.29,17.3 A 8.2,8.2 0 1 1 19.71,17.3"));

    private static readonly Geometry SpeedNeedleGeometry = Freeze(Geometry.Parse(
        "M 12,14.5 L 15.8,10.7"));

    // Видеокамера: корпус со скруглёнными углами + объектив справа, центр (12,12).
    private static readonly Geometry VideoGeometry = Freeze(Geometry.Parse(
        "M 6,6 H 12.5 A 3,3 0 0 1 15.5,9 V 15 A 3,3 0 0 1 12.5,18 H 6 A 3,3 0 0 1 3,15 V 9 A 3,3 0 0 1 6,6 Z " +
        "M 15.5,10.5 L 21,7.5 V 16.5 L 15.5,13.5"));

    // Микрофон: капсула, скоба и стойка, центр (12,12).
    private static readonly Geometry MicGeometry = Freeze(Geometry.Parse(
        "M 12,3.5 A 2.8,2.8 0 0 1 14.8,6.3 V 10.7 A 2.8,2.8 0 0 1 9.2,10.7 V 6.3 A 2.8,2.8 0 0 1 12,3.5 Z " +
        "M 6,11 V 11.5 A 6,6 0 0 1 18,11.5 V 11 " +
        "M 12,17.5 V 21 M 8.5,21 H 15.5"));

    // Солнце: круг r=3.8 и восемь лучей, центр (12,12).
    private static readonly Geometry BrightnessGeometry = Freeze(Geometry.Parse(
        "M 12,8.2 A 3.8,3.8 0 1 1 12,15.8 A 3.8,3.8 0 1 1 12,8.2 Z " +
        "M 18.2,12 H 20.8 M 5.8,12 H 3.2 M 12,18.2 V 20.8 M 12,5.8 V 3.2 " +
        "M 16.38,16.38 L 18.22,18.22 M 7.62,7.62 L 5.78,5.78 " +
        "M 16.38,7.62 L 18.22,5.78 M 7.62,16.38 L 5.78,18.22"));

    // Открытый глаз с контуром зрачка, центр (12,12).
    private static readonly Geometry EyeGeometry = Freeze(Geometry.Parse(
        "M 2.5,12 C 5.5,7.2 8.6,5.2 12,5.2 C 15.4,5.2 18.5,7.2 21.5,12 " +
        "C 18.5,16.8 15.4,18.8 12,18.8 C 8.6,18.8 5.5,16.8 2.5,12 Z " +
        "M 12,9.2 A 2.8,2.8 0 1 1 12,14.8 A 2.8,2.8 0 1 1 12,9.2 Z"));

    // Перечёркнутый глаз (интерфейс скрыт), центр (12,12).
    private static readonly Geometry EyeOffGeometry = Freeze(Geometry.Parse(
        "M 2.5,12 C 5.5,7.2 8.6,5.2 12,5.2 C 15.4,5.2 18.5,7.2 21.5,12 " +
        "C 18.5,16.8 15.4,18.8 12,18.8 C 8.6,18.8 5.5,16.8 2.5,12 Z " +
        "M 12,9.2 A 2.8,2.8 0 1 1 12,14.8 A 2.8,2.8 0 1 1 12,9.2 Z " +
        "M 4,20 L 20,4"));

    // Двойная нота (микс по треку), центр (12,12).
    private static readonly Geometry MusicNoteGeometry = Freeze(Geometry.Parse(
        "M 10.3,7 V 17.3 M 18.3,5 V 15.3 M 10.3,7 L 18.3,5 M 10.3,10.4 L 18.3,8.4 " +
        "M 8,15 A 2.3,2.3 0 1 1 8,19.6 A 2.3,2.3 0 1 1 8,15 Z " +
        "M 16,13 A 2.3,2.3 0 1 1 16,17.6 A 2.3,2.3 0 1 1 16,13 Z"));

    // Фотография: рамка, солнце и горы, центр (12,12).
    private static readonly Geometry PhotoGeometry = Freeze(Geometry.Parse(
        "M 6.5,4.5 H 17.5 A 3.5,3.5 0 0 1 21,8 V 16 A 3.5,3.5 0 0 1 17.5,19.5 H 6.5 " +
        "A 3.5,3.5 0 0 1 3,16 V 8 A 3.5,3.5 0 0 1 6.5,4.5 Z " +
        "M 8.5,7.8 A 1.5,1.5 0 1 1 8.5,10.8 A 1.5,1.5 0 1 1 8.5,7.8 Z " +
        "M 4.5,17 L 8.8,13 L 12.3,16 L 15.2,13.2 L 19.5,17.2"));

    // Звезда (избранное): пятиконечная, по центру 24×24; при Filled заливается цветом штриха.
    private static readonly Geometry StarGeometry = Freeze(Geometry.Parse(
        "M 12,3.5 L 14.7,9.1 L 20.9,10 L 16.4,14.4 L 17.5,20.6 " +
        "L 12,17.7 L 6.5,20.6 L 7.6,14.4 L 3.1,10 L 9.3,9.1 Z"));

    // Папка с язычком, центр (12,12).
    private static readonly Geometry FolderGeometry = Freeze(Geometry.Parse(
        "M 3,7.6 A 1.8,1.8 0 0 1 4.8,5.8 H 9.2 L 11.3,8 H 19.2 A 1.8,1.8 0 0 1 21,9.8 " +
        "V 17.2 A 1.8,1.8 0 0 1 19.2,19 H 4.8 A 1.8,1.8 0 0 1 3,17.2 Z"));

    // Настройки: три ползунка с круглыми бегунками, центр (12,12).
    private static readonly Geometry SettingsGeometry = Freeze(Geometry.Parse(
        "M 4,7 H 6.8 M 11.2,7 H 20 M 9,4.8 A 2.2,2.2 0 1 1 9,9.2 A 2.2,2.2 0 1 1 9,4.8 Z " +
        "M 4,12 H 12.8 M 17.2,12 H 20 M 15,9.8 A 2.2,2.2 0 1 1 15,14.2 A 2.2,2.2 0 1 1 15,9.8 Z " +
        "M 4,17 H 5.8 M 10.2,17 H 20 M 8,14.8 A 2.2,2.2 0 1 1 8,19.2 A 2.2,2.2 0 1 1 8,14.8 Z"));

    // Крестик закрытия.
    private static readonly Geometry CloseGeometry = Freeze(Geometry.Parse(
        "M 6,6 L 18,18 M 18,6 L 6,18"));

    // Свернуть окно.
    private static readonly Geometry MinimizeGeometry = Freeze(Geometry.Parse(
        "M 5,12 H 19"));

    // Развернуть окно.
    private static readonly Geometry MaximizeGeometry = Freeze(Geometry.Parse(
        "M 7,5.5 H 17 A 1.5,1.5 0 0 1 18.5,7 V 17 A 1.5,1.5 0 0 1 17,18.5 " +
        "H 7 A 1.5,1.5 0 0 1 5.5,17 V 7 A 1.5,1.5 0 0 1 7,5.5 Z"));

    // Восстановить окно из развёрнутого.
    private static readonly Geometry RestoreGeometry = Freeze(Geometry.Parse(
        "M 8.5,8.5 V 6.5 A 1.5,1.5 0 0 1 10,5 H 17.5 A 1.5,1.5 0 0 1 19,6.5 V 14 " +
        "A 1.5,1.5 0 0 1 17.5,15.5 H 15.5 " +
        "M 6.5,8.5 H 14.5 A 1.5,1.5 0 0 1 16,10 V 17.5 A 1.5,1.5 0 0 1 14.5,19 " +
        "H 6.5 A 1.5,1.5 0 0 1 5,17.5 V 10 A 1.5,1.5 0 0 1 6.5,8.5 Z"));

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind),
        typeof(PlayerIconKind),
        typeof(PlayerIcon),
        new FrameworkPropertyMetadata(PlayerIconKind.PlayPause, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsPlayingProperty = DependencyProperty.Register(
        nameof(IsPlaying),
        typeof(bool),
        typeof(PlayerIcon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
        nameof(Stroke),
        typeof(Brush),
        typeof(PlayerIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Дополнительный цвет акцентной детали (например, стрелки спидометра).</summary>
    public static readonly DependencyProperty HighlightStrokeProperty = DependencyProperty.Register(
        nameof(HighlightStroke),
        typeof(Brush),
        typeof(PlayerIcon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness),
        typeof(double),
        typeof(PlayerIcon),
        new FrameworkPropertyMetadata(1.8, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FilledProperty = DependencyProperty.Register(
        nameof(Filled),
        typeof(bool),
        typeof(PlayerIcon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public PlayerIcon()
    {
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
    }

    public PlayerIconKind Kind
    {
        get => (PlayerIconKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public bool IsPlaying
    {
        get => (bool)GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    public Brush? Stroke
    {
        get => (Brush?)GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public Brush? HighlightStroke
    {
        get => (Brush?)GetValue(HighlightStrokeProperty);
        set => SetValue(HighlightStrokeProperty, value);
    }

    public double StrokeThickness
    {
        get => (double)GetValue(StrokeThicknessProperty);
        set => SetValue(StrokeThicknessProperty, value);
    }

    public bool Filled
    {
        get => (bool)GetValue(FilledProperty);
        set => SetValue(FilledProperty, value);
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

        var geometry = Kind switch
        {
            PlayerIconKind.Shuffle => ShuffleGeometry,
            PlayerIconKind.Previous => PreviousGeometry,
            PlayerIconKind.Next => NextGeometry,
            PlayerIconKind.Repeat => RepeatGeometry,
            PlayerIconKind.Heart => HeartGeometry,
            PlayerIconKind.PlaylistAdd => PlaylistAddGeometry,
            PlayerIconKind.Speed => SpeedGeometry,
            PlayerIconKind.Download => DownloadGeometry,
            PlayerIconKind.Video => VideoGeometry,
            PlayerIconKind.Mic => MicGeometry,
            PlayerIconKind.Brightness => BrightnessGeometry,
            PlayerIconKind.Eye => EyeGeometry,
            PlayerIconKind.EyeOff => EyeOffGeometry,
            PlayerIconKind.MusicNote => MusicNoteGeometry,
            PlayerIconKind.Photo => PhotoGeometry,
            PlayerIconKind.Star => StarGeometry,
            PlayerIconKind.Folder => FolderGeometry,
            PlayerIconKind.Settings => SettingsGeometry,
            PlayerIconKind.Close => CloseGeometry,
            PlayerIconKind.Minimize => MinimizeGeometry,
            PlayerIconKind.Maximize => MaximizeGeometry,
            PlayerIconKind.Restore => RestoreGeometry,
            _ => IsPlaying ? PauseGeometry : PlayGeometry,
        };

        var brush = Stroke ?? TryFindResource("MutedBrush") as Brush ?? Brushes.White;
        var thickness = Math.Max(0.5, StrokeThickness);
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();

        // Иконки описаны в системе координат 24x24: масштабируем целиком,
        // чтобы толщина штриха сохраняла пропорции при любом размере.
        var scale = Math.Min(width, height) / 24.0;
        var offsetX = (width - 24.0 * scale) / 2.0;
        var offsetY = (height - 24.0 * scale) / 2.0;

        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, offsetX, offsetY));
        if (Kind is PlayerIconKind.Heart or PlayerIconKind.Star && Filled)
        {
            dc.DrawGeometry(brush, null, geometry);
        }
        else
        {
            dc.DrawGeometry(null, pen, geometry);

            if (Kind == PlayerIconKind.Speed)
            {
                var needleBrush = HighlightStroke ?? brush;
                var needlePen = ReferenceEquals(needleBrush, brush)
                    ? pen
                    : new Pen(needleBrush, thickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round,
                    };
                if (!needlePen.IsFrozen)
                {
                    needlePen.Freeze();
                }

                dc.DrawGeometry(null, needlePen, SpeedNeedleGeometry);
            }
        }

        dc.Pop();
    }

    private static Geometry Freeze(Geometry geometry)
    {
        if (geometry.CanFreeze)
        {
            geometry.Freeze();
        }

        return geometry;
    }
}
