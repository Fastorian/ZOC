using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class AlbumWindow : Window
{
    private readonly IReadOnlyList<VkAudioTrack> _tracks;
    private readonly MusicPlayerViewModel _player;

    public AlbumWindow(
        VkAudioAlbum album,
        IReadOnlyList<VkAudioTrack> tracks,
        MusicPlayerViewModel player)
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(420, work.Width - 32));
        Height = Math.Min(Height, Math.Max(360, work.Height - 32));
        _tracks = tracks;
        _player = player;
        DataContext = player.Owner;
        AlbumTitle.Text = string.IsNullOrWhiteSpace(album.Title) ? "Альбом" : album.Title;
        AlbumSubtitle.Text = tracks.FirstOrDefault()?.DisplayArtist ?? string.Empty;
        InitialText.Text = AlbumTitle.Text.Length > 0
            ? AlbumTitle.Text[..1].ToUpperInvariant()
            : "♪";
        CoverImage.SourceUrl = album.Thumb?.Best ?? tracks.FirstOrDefault()?.ThumbUrl;
        TrackList.ItemsSource = tracks;
        EmptyTracksText.Visibility = tracks.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void PlayTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VkAudioTrack track })
        {
            _player.PlayQueue(_tracks, track);
        }
    }

    private void TrackList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)
            || e.OriginalSource is ButtonBase)
        {
            return;
        }

        if (TrackList.SelectedItem is VkAudioTrack track)
        {
            _player.PlayQueue(_tracks, track);
            e.Handled = true;
        }
    }

    private void TrackList_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || e.ClickCount > 1
            || IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not VkAudioTrack track)
        {
            return;
        }

        _player.PlayQueue(_tracks, track);
        e.Handled = true;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T match)
            {
                return match;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
