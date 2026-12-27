using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Zoc.App.Services;

namespace Zoc.App;

public partial class ProfileEditWindow : Window
{
    private string? _selectedAvatarPath;
    private bool _removeAvatar;

    public ProfileEditWindow(
        string title,
        string firstName,
        string lastName,
        string? currentAvatarUrl,
        string initial)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        TitleText.Text = title;
        FirstNameBox.Text = firstName;
        LastNameBox.Text = lastName;
        InitialText.Text = initial;
        if (!string.IsNullOrWhiteSpace(currentAvatarUrl))
        {
            AvatarImage.SourceUrl = currentAvatarUrl;
        }

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                DialogResult = false;
            }
        };
        Loaded += (_, _) => FirstNameBox.Focus();
    }

    public string FirstNameValue => FirstNameBox.Text.Trim();
    public string LastNameValue => LastNameBox.Text.Trim();
    public string? SelectedAvatarPath => _selectedAvatarPath;
    public bool RemoveAvatar => _removeAvatar;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void ChooseAvatar_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите фото профиля",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _selectedAvatarPath = dialog.FileName;
        _removeAvatar = false;
        AvatarImage.SourceUrl = dialog.FileName;
    }

    private void RemoveAvatar_Click(object sender, RoutedEventArgs e)
    {
        _selectedAvatarPath = null;
        _removeAvatar = true;
        AvatarImage.SourceUrl = null;
        InitialText.Text = string.IsNullOrWhiteSpace(FirstNameBox.Text)
            ? "?"
            : FirstNameBox.Text.Trim()[..1].ToUpperInvariant();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
