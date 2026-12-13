using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Zoc.App.Services;

namespace Zoc.App;

public partial class ProfileCodeWindow : Window
{
    private readonly string? _exportCode;

    public ProfileCodeWindow()
        : this(null)
    {
    }

    public ProfileCodeWindow(string? exportCode)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        _exportCode = exportCode;
        if (!string.IsNullOrWhiteSpace(exportCode))
        {
            HeaderText.Text = "Код профиля создан";
            HeaderHint.Text = "Скопируйте код и отправьте его другому человеку. Его можно вставить в ZOC или r2modman.";
            CodeBox.Text = exportCode;
            CodeBox.IsReadOnly = true;
            ContinueButton.Content = "Копировать";
            CancelButton.Content = "Закрыть";
            StatusText.Text = "Код действует как обычный код профиля Thunderstore.";
            Loaded += (_, _) => CodeBox.SelectAll();
        }
        else
        {
            Loaded += (_, _) => CodeBox.Focus();
        }
    }

    public string Code { get; private set; } = string.Empty;

    private void CodeBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_exportCode))
        {
            return;
        }

        var value = CodeBox.Text.Trim();
        if (value.Length == 0)
        {
            CodeCountText.Text = "0/36";
            CodeCountText.Foreground = (Brush)FindResource("MutedBrush");
            ErrorText.Visibility = Visibility.Collapsed;
            return;
        }

        if (Guid.TryParse(value, out _))
        {
            CodeCountText.Text = "код готов";
            CodeCountText.Foreground = (Brush)FindResource("SuccessBrush");
            ErrorText.Visibility = Visibility.Collapsed;
            return;
        }

        CodeCountText.Text = $"{value.Length}/36";
        CodeCountText.Foreground = (Brush)FindResource("WarningBrush");
    }

    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_exportCode))
        {
            try
            {
                Clipboard.SetText(_exportCode);
                StatusText.Text = "Код скопирован в буфер обмена.";
            }
            catch (Exception ex)
            {
                ShowError("Не удалось скопировать код: " + ex.Message);
                return;
            }

            DialogResult = true;
            Close();
            return;
        }

        var code = CodeBox.Text.Trim().Trim('"', '\'');
        if (code.Length == 0)
        {
            ShowError("Вставьте код профиля.");
            return;
        }

        if (!Guid.TryParse(code, out _))
        {
            ShowError("Код должен быть полным UUID из 36 символов. "
                      + "Скопируйте его из r2modman целиком, например: "
                      + "00000000-0000-0000-0000-000000000000.");
            return;
        }

        Code = code;
        DialogResult = true;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        StatusText.Text = "Проверьте код и попробуйте снова.";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            Continue_Click(sender, e);
            e.Handled = true;
        }
    }
}
