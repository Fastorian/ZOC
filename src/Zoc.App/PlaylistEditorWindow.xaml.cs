using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Zoc.App.ViewModels;
using Zoc.Core;

namespace Zoc.App;

public partial class PlaylistEditorWindow : Window
{
    private readonly MusicViewModel _viewModel;
    private readonly VkPlaylist? _playlist;
    private readonly VkAudioTrack? _seedTrack;
    private readonly ObservableCollection<VkAudioTrack> _available = new();
    private readonly ObservableCollection<VkAudioTrack> _selected = new();
    private string? _coverPath;
    private bool _saving;

    public PlaylistEditorWindow(
        MusicViewModel viewModel,
        VkPlaylist? playlist,
        VkAudioTrack? seedTrack)
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(520, work.Width - 32));
        Height = Math.Min(Height, Math.Max(420, work.Height - 32));
        _viewModel = viewModel;
        _playlist = playlist;
        _seedTrack = seedTrack;
        HeaderText.Text = playlist is null ? "Новый плейлист" : "Редактировать плейлист";
        TitleBox.Text = playlist?.Title ?? string.Empty;
        _coverPath = playlist?.LocalPhotoPath;
        CoverPreview.SourceUrl = _coverPath;
        DeleteButton.Visibility = playlist is null ? Visibility.Collapsed : Visibility.Visible;

        AvailableList.ItemsSource = _available;
        SelectedList.ItemsSource = _selected;
        _selected.CollectionChanged += (_, _) => UpdateSelectedCount();

        Loaded += Window_Loaded;
    }

    private string PlaylistCoverDir =>
        Path.Combine(AppPaths.DataDir, "playlist-covers");

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var source = _viewModel.EditorFavorites.Take(200).ToList();
            if (_playlist is not null)
            {
                var tracks = await _viewModel.GetPlaylistTracksForEditorAsync(_playlist);
                foreach (var track in tracks)
                {
                    _selected.Add(track);
                }
            }

            if (_seedTrack is not null
                && _selected.All(item => item.Key != _seedTrack.Key))
            {
                _selected.Insert(0, _seedTrack);
            }

            foreach (var track in source)
            {
                if (_selected.All(item => item.Key != track.Key))
                {
                    _available.Add(track);
                }
            }

            UpdateSelectedCount();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось загрузить плейлист: " + ex.Message;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void UpdateSelectedCount()
    {
        SelectedCountText.Text = _selected.Count == 0 ? string.Empty : $"({_selected.Count})";
    }

    private void AddTrack(VkAudioTrack? track)
    {
        if (track is null || _selected.Any(item => item.Key == track.Key))
        {
            return;
        }

        _selected.Add(track);
        _available.Remove(track);
    }

    private void RemoveTrack(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        _selected.Remove(track);
        if (_available.All(item => item.Key != track.Key))
        {
            _available.Insert(0, track);
        }
    }

    private void AddTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VkAudioTrack track })
        {
            AddTrack(track);
        }
    }

    private void RemoveTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: VkAudioTrack track })
        {
            RemoveTrack(track);
        }
    }

    private void AvailableList_MouseDoubleClick(object sender, MouseButtonEventArgs e) =>
        AddTrack(AvailableList.SelectedItem as VkAudioTrack);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchClearButton?.Visibility = SearchBox.Text.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchBox.Focus();
        await SearchAsync();
    }

    private async void Search_Click(object sender, RoutedEventArgs e) => await SearchAsync();

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchAsync();
        }
    }

    private async System.Threading.Tasks.Task SearchAsync()
    {
        var query = SearchBox.Text.Trim();
        _available.Clear();
        try
        {
            IReadOnlyList<VkAudioTrack> tracks = string.IsNullOrWhiteSpace(query)
                ? _viewModel.EditorFavorites.Take(200).ToList()
                : await _viewModel.SearchForEditorAsync(query);
            foreach (var track in tracks)
            {
                if (_selected.All(item => item.Key != track.Key))
                {
                    _available.Add(track);
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Поиск не удался: " + ex.Message;
        }
    }

    private void ChooseCover_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите обложку плейлиста",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp",
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(PlaylistCoverDir);
            var extension = Path.GetExtension(dialog.FileName);
            var target = Path.Combine(PlaylistCoverDir, Guid.NewGuid().ToString("N") + extension);
            File.Copy(dialog.FileName, target, overwrite: true);
            _coverPath = target;
            CoverPreview.SourceUrl = target;
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось прикрепить картинку: " + ex.Message;
        }
    }

    private void ClearCover_Click(object sender, RoutedEventArgs e)
    {
        _coverPath = null;
        CoverPreview.SourceUrl = null;
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is null || _saving)
        {
            return;
        }

        var answer = ZocMessageBox.Show(
            $"Удалить плейлист «{_playlist.Title}»? Это действие нельзя отменить.",
            "Удаление плейлиста",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _saving = true;
        DeleteButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        StatusText.Text = "Удаляем...";
        try
        {
            if (await _viewModel.DeletePlaylistAsync(_playlist))
            {
                DialogResult = true;
            }
            else
            {
                StatusText.Text = string.IsNullOrWhiteSpace(_viewModel.ErrorText)
                    ? "Не удалось удалить плейлист."
                    : _viewModel.ErrorText;
            }
        }
        finally
        {
            _saving = false;
            DeleteButton.IsEnabled = true;
            SaveButton.IsEnabled = true;
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving)
        {
            return;
        }

        var title = TitleBox.Text.Trim();
        if (title.Length == 0)
        {
            StatusText.Text = "Введите название плейлиста.";
            return;
        }

        _saving = true;
        SaveButton.IsEnabled = false;
        StatusText.Text = "Сохраняю…";
        try
        {
            var success = await _viewModel.SavePlaylistAsync(
                _playlist,
                title,
                _coverPath,
                _selected.ToList());
            if (success)
            {
                DialogResult = true;
            }
            else
            {
                StatusText.Text = string.IsNullOrWhiteSpace(_viewModel.ErrorText)
                    ? "Не удалось сохранить плейлист."
                    : _viewModel.ErrorText;
            }
        }
        finally
        {
            _saving = false;
            SaveButton.IsEnabled = true;
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
