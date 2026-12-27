using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using Zoc.Core;

namespace Zoc.App;

public partial class MusicPlaylistPickerWindow : Window
{
    public MusicPlaylistPickerWindow()
    {
        InitializeComponent();
        var work = SystemParameters.WorkArea;
        Width = Math.Min(Width, Math.Max(360, work.Width - 32));
        Height = Math.Min(Height, Math.Max(360, work.Height - 32));
    }

    public MusicPlaylistPickerWindow(
        IEnumerable<VkPlaylist> playlists,
        string serviceName = "VK")
        : this()
    {
        ServiceHint.Text = $"Выберите плейлист {serviceName}:";
        PlaylistList.ItemsSource = playlists;
        if (PlaylistList.Items.Count > 0)
        {
            PlaylistList.SelectedIndex = 0;
        }
    }

    public VkPlaylist? SelectedPlaylist => PlaylistList.SelectedItem as VkPlaylist;

    public bool CreateRequested { get; private set; }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void PlaylistList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedPlaylist is not null)
        {
            DialogResult = true;
        }
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPlaylist is null)
        {
            return;
        }

        DialogResult = true;
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        CreateRequested = true;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
