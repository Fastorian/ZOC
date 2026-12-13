using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class ConverterPresetDialog : Window
{
    private readonly ConverterPreset _preset;
    private bool _loading = true;

    public ConverterPresetDialog(ConverterPreset? existing)
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(480, work.Width - 32));
        Height = Math.Min(Height, Math.Max(480, work.Height - 40));
        MaxHeight = Math.Max(480, work.Height - 20);
        _preset = existing is null
            ? new ConverterPreset
            {
                Kind = ConverterPresetKind.Image,
                Format = "jpg",
                Quality = 80,
                MaxSide = 1920,
            }
            : Clone(existing);

        HeaderText.Text = existing is null
            ? "\u041d\u043e\u0432\u044b\u0439 \u0448\u0430\u0431\u043b\u043e\u043d"
            : "\u0420\u0435\u0434\u0430\u043a\u0442\u0438\u0440\u043e\u0432\u0430\u0442\u044c \u0448\u0430\u0431\u043b\u043e\u043d";
        _loading = true;

        KindBox.SelectedIndex = (int)_preset.Kind;
        NameBox.Text = _preset.Name;
        QualitySlider.Value = _preset.Quality;
        QualityValue.Text = _preset.Quality.ToString();
        GrayscaleBox.IsChecked = _preset.Grayscale;
        StripBox.IsChecked = _preset.StripMetadata;
        MuteBox.IsChecked = _preset.Mute;

        PopulateFormats();
        PopulateSizes();
        PopulateVideo();
        PopulateAudio();

        _loading = false;
        ShowPanels();
        UpdateSummary();

        SizeBox.SelectionChanged += (_, _) => SizeSelectionChanged();
        HeightBox.SelectionChanged += (_, _) => HeightChanged();
        VideoQualityBox.SelectionChanged += (_, _) => VideoQualityChanged();
        BitrateBox.SelectionChanged += (_, _) => BitrateChanged();
        GrayscaleBox.Checked += (_, _) => SetGrayscale(true);
        GrayscaleBox.Unchecked += (_, _) => SetGrayscale(false);
        StripBox.Checked += (_, _) => SetStrip(true);
        StripBox.Unchecked += (_, _) => SetStrip(false);
        MuteBox.Checked += (_, _) => SetMute(true);
        MuteBox.Unchecked += (_, _) => SetMute(false);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
            }
        };
    }

    public ConverterPreset? Result { get; private set; }

    private static ConverterPreset Clone(ConverterPreset preset) => new()
    {
        Id = preset.Id,
        Name = preset.Name,
        Kind = preset.Kind,
        Format = preset.Format,
        Quality = preset.Quality,
        MaxSide = preset.MaxSide,
        Percent = preset.Percent,
        Grayscale = preset.Grayscale,
        StripMetadata = preset.StripMetadata,
        Height = preset.Height,
        VideoQuality = preset.VideoQuality,
        Mute = preset.Mute,
        Bitrate = preset.Bitrate,
    };

    private void PopulateFormats()
    {
        _loading = true;
        var formats = _preset.Kind switch
        {
            ConverterPresetKind.Video => new[] { "mp4", "webm" },
            ConverterPresetKind.Audio => new[] { "mp3", "m4a", "opus", "flac" },
            _ => new[] { ConverterPreset.SameFormat, "jpg", "png", "webp", "avif" },
        };
        var labels = new List<string>();
        foreach (var format in formats)
        {
            labels.Add(format == ConverterPreset.SameFormat
                ? "\u0422\u043e\u0442 \u0436\u0435 \u0444\u043e\u0440\u043c\u0430\u0442"
                : format.ToUpperInvariant());
        }

        FormatBox.ItemsSource = labels;
        var index = Array.IndexOf(formats, _preset.Format);
        FormatBox.SelectedIndex = index >= 0 ? index : 0;
        if (index < 0)
        {
            _preset.Format = formats[0];
        }

        _loading = false;
        ShowPanels();
        UpdateSummary();
    }

    private void PopulateSizes()
    {
        _loading = true;
        SizeBox.SelectedIndex = _preset.MaxSide switch
        {
            3840 => 2,
            1920 => 3,
            1280 => 4,
            800 => 5,
            _ => _preset.Percent == 50 ? 1 : 0,
        };
        _loading = false;
    }

    private void PopulateVideo()
    {
        _loading = true;
        HeightBox.SelectedIndex = _preset.Height switch
        {
            1080 => 1,
            720 => 2,
            480 => 3,
            _ => 0,
        };
        VideoQualityBox.SelectedIndex = (int)_preset.VideoQuality;
        _loading = false;
    }

    private void PopulateAudio()
    {
        _loading = true;
        var rates = new[] { 96, 128, 192, 256, 320 };
        var index = Array.IndexOf(rates, _preset.Bitrate);
        BitrateBox.SelectedIndex = index >= 0 ? index : 2;
        _loading = false;
    }

    private void KindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        _preset.Kind = (ConverterPresetKind)Math.Clamp(KindBox.SelectedIndex, 0, 2);
        _preset.Format = _preset.Kind switch
        {
            ConverterPresetKind.Video => "mp4",
            ConverterPresetKind.Audio => "mp3",
            _ => "jpg",
        };
        PopulateFormats();
    }

    private void FormatBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || FormatBox.SelectedIndex < 0)
        {
            return;
        }

        var formats = _preset.Kind switch
        {
            ConverterPresetKind.Video => new[] { "mp4", "webm" },
            ConverterPresetKind.Audio => new[] { "mp3", "m4a", "opus", "flac" },
            _ => new[] { ConverterPreset.SameFormat, "jpg", "png", "webp", "avif" },
        };
        var index = Math.Clamp(FormatBox.SelectedIndex, 0, formats.Length - 1);
        _preset.Format = formats[index];
        ShowPanels();
        UpdateSummary();
    }

    private void ShowPanels()
    {
        ImagePanel.Visibility = _preset.Kind == ConverterPresetKind.Image
            ? Visibility.Visible
            : Visibility.Collapsed;
        VideoPanel.Visibility = _preset.Kind == ConverterPresetKind.Video
            ? Visibility.Visible
            : Visibility.Collapsed;
        AudioPanel.Visibility = _preset.Kind == ConverterPresetKind.Audio
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_preset.Kind == ConverterPresetKind.Image)
        {
            var lossless = _preset.Format is "png";
            QualitySlider.IsEnabled = !lossless;
            QualityValue.Opacity = lossless ? 0.4 : 1;
        }
    }

    private void QualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || _preset is null)
        {
            return;
        }

        _preset.Quality = (int)Math.Round(e.NewValue);
        if (QualityValue is not null)
        {
            QualityValue.Text = _preset.Quality.ToString();
        }

        UpdateSummary();
    }

    private void SizeSelectionChanged()
    {
        if (_loading)
        {
            return;
        }

        switch (SizeBox.SelectedIndex)
        {
            case 1:
                _preset.Percent = 50;
                _preset.MaxSide = null;
                break;
            case 2:
            case 3:
            case 4:
            case 5:
                _preset.MaxSide = SizeBox.SelectedIndex switch
                {
                    2 => 3840,
                    3 => 1920,
                    4 => 1280,
                    _ => 800,
                };
                _preset.Percent = null;
                break;
            default:
                _preset.MaxSide = null;
                _preset.Percent = null;
                break;
        }

        UpdateSummary();
    }

    private void HeightChanged()
    {
        if (_loading)
        {
            return;
        }

        _preset.Height = HeightBox.SelectedIndex switch
        {
            1 => 1080,
            2 => 720,
            3 => 480,
            _ => null,
        };
        UpdateSummary();
    }

    private void VideoQualityChanged()
    {
        if (_loading)
        {
            return;
        }

        _preset.VideoQuality = (ConverterVideoQuality)Math.Clamp(VideoQualityBox.SelectedIndex, 0, 2);
        UpdateSummary();
    }

    private void BitrateChanged()
    {
        if (_loading)
        {
            return;
        }

        _preset.Bitrate = BitrateBox.SelectedIndex switch
        {
            0 => 96,
            1 => 128,
            2 => 192,
            3 => 256,
            4 => 320,
            _ => 192,
        };
        UpdateSummary();
    }

    private void SetGrayscale(bool value)
    {
        if (_loading)
        {
            return;
        }

        _preset.Grayscale = value;
        UpdateSummary();
    }

    private void SetStrip(bool value)
    {
        if (_loading)
        {
            return;
        }

        _preset.StripMetadata = value;
        UpdateSummary();
    }

    private void SetMute(bool value)
    {
        if (_loading)
        {
            return;
        }

        _preset.Mute = value;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var wheel = ConverterViewModel.PresetWheelName(_preset);
        SummaryText.Text = $"{wheel} \u00b7 {ConverterViewModel.PresetSummary(_preset)}";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ApplySelections();
        Result = _preset;
        DialogResult = true;
    }

    private void ApplySelections()
    {
        if (KindBox.SelectedIndex >= 0)
        {
            _preset.Kind = (ConverterPresetKind)Math.Clamp(KindBox.SelectedIndex, 0, 2);
        }

        var formats = FormatsForKind();
        if (FormatBox.SelectedIndex >= 0)
        {
            _preset.Format = formats[Math.Clamp(FormatBox.SelectedIndex, 0, formats.Length - 1)];
        }

        _preset.Name = NameBox.Text.Trim();
        _preset.Quality = (int)Math.Round(QualitySlider.Value);
        _preset.Grayscale = GrayscaleBox.IsChecked == true;
        _preset.StripMetadata = StripBox.IsChecked == true;
        _preset.Mute = MuteBox.IsChecked == true;
        SizeSelectionChanged();
        HeightChanged();
        VideoQualityChanged();
        BitrateChanged();
    }

    private string[] FormatsForKind() => _preset.Kind switch
    {
        ConverterPresetKind.Video => new[] { "mp4", "webm" },
        ConverterPresetKind.Audio => new[] { "mp3", "m4a", "opus", "flac" },
        _ => new[] { ConverterPreset.SameFormat, "jpg", "png", "webp", "avif" },
    };

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
