using System;
using System.Windows;
using System.Windows.Input;
using Zoc.Core;

namespace Zoc.App;

/// <summary>Запрос пароля для экспорта/импорта профиля с аккаунтами.</summary>
public partial class ProfilePasswordWindow : Window
{
    private readonly bool _confirm;

    public ProfilePasswordWindow(string title, string subtitle, bool confirm)
    {
        InitializeComponent();
        HeaderText.Text = title;
        SubtitleText.Text = subtitle;
        _confirm = confirm;
        ConfirmPanel.Visibility = confirm ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => PasswordBoxInput.Focus();
    }

    public string Password { get; private set; } = string.Empty;

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var password = PasswordBoxInput.Password ?? string.Empty;
        if (password.Length < ProfileTransfer.MinPasswordLength)
        {
            ShowError($"Пароль должен быть не короче {ProfileTransfer.MinPasswordLength} символов.");
            return;
        }

        if (_confirm && !string.Equals(password, ConfirmBox.Password ?? string.Empty, StringComparison.Ordinal))
        {
            ShowError("Пароли не совпадают. Введите одинаковый пароль в оба поля.");
            return;
        }

        Password = password;
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // Кнопка мыши уже отпущена.
            }
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
        PasswordBoxInput.Focus();
        PasswordBoxInput.SelectAll();
    }
}
