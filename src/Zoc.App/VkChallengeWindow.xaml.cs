using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Zoc.Core;

namespace Zoc.App;

public partial class VkChallengeWindow : Window
{
    private readonly VkChallengeResendHandler? _resend;
    private CancellationTokenSource? _resendCts;
    private bool _closed;

    public VkChallengeWindow()
        : this("Введите код подтверждения VK.", null)
    {
    }

    public VkChallengeWindow(
        string message,
        byte[]? captchaImage,
        VkChallengeResendHandler? resend = null)
    {
        InitializeComponent();
        MessageText.Text = message;
        _resend = resend;
        if (resend is not null)
        {
            ResendButton.Visibility = Visibility.Visible;
        }

        if (captchaImage is { Length: > 0 })
        {
            try
            {
                using var stream = new MemoryStream(captchaImage);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                CaptchaImage.Source = bitmap;
                CaptchaPanel.Visibility = Visibility.Visible;
            }
            catch (Exception)
            {
                CaptchaPanel.Visibility = Visibility.Collapsed;
            }
        }

        ContentRendered += (_, _) =>
        {
            CodeBox.Focus();
            CodeBox.SelectAll();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            try { _resendCts?.Cancel(); } catch (Exception) { }
            _resendCts?.Dispose();
            _resendCts = null;
        };
    }

    public string Value => CodeBox.Text.Trim();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private async void Resend_Click(object sender, RoutedEventArgs e)
    {
        if (_resend is null || _closed)
        {
            return;
        }

        _resendCts?.Cancel();
        _resendCts?.Dispose();
        _resendCts = new CancellationTokenSource();
        var token = _resendCts.Token;
        ResendButton.IsEnabled = false;
        ResendStatusText.Visibility = Visibility.Visible;
        ResendStatusText.Text = "Отправляем код…";
        try
        {
            var status = await _resend(token);
            if (_closed)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(status))
            {
                ResendStatusText.Text = status;
            }
            else
            {
                ResendStatusText.Text = "Запрос на отправку кода выполнен.";
            }
        }
        catch (OperationCanceledException)
        {
            // Окно закрыли.
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                ResendStatusText.Text = "Не удалось отправить код: " + ex.Message;
            }
        }
        finally
        {
            if (!_closed)
            {
                ResendButton.IsEnabled = true;
            }
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
