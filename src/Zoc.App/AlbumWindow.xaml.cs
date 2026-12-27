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
    private readonly VkAudioAlbum _album;
    private readonly IReadOnlyList<VkAudioTrack> _tracks;
    private readonly MusicPlayerViewModel _player;
    private readonly bool _isYandex;

    public AlbumWindow(
        VkAudioAlbum album,
        IReadOnlyList<VkAudioTrack> tracks,
        MusicPlayerViewModel player,
        bool isYandex = false)
    {
        InitializeComponent();
        Left = -32000;
        Top = -32000;
        _album = album;
        _tracks = tracks;
        _player = player;
        _isYandex = isYandex;
        DataContext = player.Owner;
        AlbumTitle.Text = string.IsNullOrWhiteSpace(album.Title) ? "Альбом" : album.Title;
        AlbumSubtitle.Text = string.IsNullOrWhiteSpace(album.Subtitle)
            ? tracks.FirstOrDefault()?.DisplayArtist ?? string.Empty
            : album.Subtitle;
        InitialText.Text = AlbumTitle.Text.Length > 0
            ? AlbumTitle.Text[..1].ToUpperInvariant()
            : "♪";
        CoverImage.SourceUrl = album.Thumb?.Best ?? tracks.FirstOrDefault()?.ThumbUrl;
        TrackList.ItemsSource = tracks;
        EmptyTracksText.Visibility = tracks.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var owner = Owner
                    ?? Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
                    ?? Application.Current?.MainWindow;
        if (owner is not null
            && owner.WindowState != WindowState.Maximized
            && owner.ActualWidth > 200
            && owner.ActualHeight > 150)
        {
            Left = owner.Left;
            Top = owner.Top;
            Width = owner.ActualWidth;
            Height = owner.ActualHeight;
        }
        else
        {
            var work = SystemParameters.WorkArea;
            Left = work.Left;
            Top = work.Top;
            Width = work.Width;
            Height = work.Height;
        }

        DialogCard.Width = Math.Max(360, Math.Min(600, Width - 40));
        DialogCard.Height = Math.Max(320, Math.Min(500, Height - 40));
    }

    private void Backdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && !DialogCard.IsMouseOver)
        {
            Close();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private async void AddToPlaylists_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MusicViewModel vm)
        {
            return;
        }

        AddToPlaylistsButton.IsEnabled = false;
        AddStatusText.Visibility = Visibility.Visible;
        AddStatusText.Text = "Добавляю…";
        try
        {
            var added = await vm.AddAlbumToSelfAsync(_album, _tracks, _isYandex);
            if (added)
            {
                AddToPlaylistsButton.Content = "Добавлено";
                AddStatusText.Text = "Альбом добавлен в «Плейлисты».";
            }
            else
            {
                AddToPlaylistsButton.IsEnabled = true;
                AddStatusText.Text = !string.IsNullOrWhiteSpace(vm.ErrorText)
                    ? vm.ErrorText
                    : !string.IsNullOrWhiteSpace(vm.StatusText)
                        ? vm.StatusText
                        : "Не удалось добавить альбом.";
            }
        }
        catch (Exception ex)
        {
            AddToPlaylistsButton.IsEnabled = true;
            AddStatusText.Text = "Не удалось добавить альбом: " + ex.Message;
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
