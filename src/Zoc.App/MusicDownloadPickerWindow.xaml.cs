using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using Zoc.Core;

namespace Zoc.App;

public partial class MusicDownloadPickerWindow : Window, INotifyPropertyChanged
{
    private string _filterText = string.Empty;

    public MusicDownloadPickerWindow()
    {
        InitializeComponent();
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = item => item is DownloadPickerRow row && MatchesFilter(row, _filterText);
        DataContext = this;
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(420, work.Width - 32));
        Height = Math.Min(Height, Math.Max(360, work.Height - 32));
    }

    public MusicDownloadPickerWindow(string title, IEnumerable<VkAudioTrack> tracks)
        : this()
    {
        WindowTitle = title;
        foreach (var track in tracks)
        {
            if (track is null)
            {
                continue;
            }

            var row = new DownloadPickerRow(track);
            row.PropertyChanged += Row_PropertyChanged;
            Rows.Add(row);
        }

        OnPropertyChanged(nameof(SelectionText));
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(DownloadSelectedText));
        OnPropertyChanged(nameof(DownloadAllText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string WindowTitle { get; } = "Скачивание треков";

    public ObservableCollection<DownloadPickerRow> Rows { get; } = new();

    public ICollectionView RowsView { get; }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (_filterText == value)
            {
                return;
            }

            _filterText = value ?? string.Empty;
            OnPropertyChanged();
            RowsView.Refresh();
        }
    }

    public int SelectedCount => Rows.Count(row => row.IsSelected);

    public string SelectionText => $"Выбрано: {SelectedCount} из {Rows.Count}";

    public string HintText => SelectedCount == 0 ? "Отметьте треки, которые нужно скачать." : string.Empty;

    public string DownloadSelectedText => $"Скачать выбранные ({SelectedCount})";

    public string DownloadAllText => $"Скачать все ({Rows.Count})";

    public IReadOnlyList<VkAudioTrack> SelectedTracks =>
        Rows.Where(row => row.IsSelected).Select(row => row.Track).ToList();

    private static bool MatchesFilter(DownloadPickerRow row, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        var haystack = (row.Title + " " + row.Artist).ToLowerInvariant();
        foreach (var token in filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void Row_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadPickerRow.IsSelected))
        {
            OnPropertyChanged(nameof(SelectedCount));
            OnPropertyChanged(nameof(SelectionText));
            OnPropertyChanged(nameof(HintText));
            OnPropertyChanged(nameof(DownloadSelectedText));
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in RowsView.Cast<DownloadPickerRow>())
        {
            row.IsSelected = true;
        }
    }

    private void ClearAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in RowsView.Cast<DownloadPickerRow>())
        {
            row.IsSelected = false;
        }
    }

    private void DownloadSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCount == 0)
        {
            return;
        }

        DialogResult = true;
    }

    private void DownloadAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in Rows)
        {
            row.IsSelected = true;
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    public sealed class DownloadPickerRow : INotifyPropertyChanged
    {
        private bool _isSelected = true;

        public DownloadPickerRow(VkAudioTrack track)
        {
            Track = track;
            Title = track.DisplayTitle;
            Artist = track.DisplayArtist;
            CoverUrl = track.ThumbUrl ?? string.Empty;
            DurationText = track.DurationText;
            Initial = string.IsNullOrWhiteSpace(Title)
                ? "♪"
                : Title.Trim()[..1].ToUpperInvariant();
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public VkAudioTrack Track { get; }
        public string Title { get; }
        public string Artist { get; }
        public string CoverUrl { get; }
        public string DurationText { get; }
        public string Initial { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }
}
