using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace Zoc.App;

public partial class VkChallengeWindow : Window
{
    public VkChallengeWindow()
        : this("Введите код подтверждения VK.", null)
    {
    }

    public VkChallengeWindow(string message, byte[]? captchaImage)
    {
        InitializeComponent();
        MessageText.Text = message;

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
    }

    public string Value => CodeBox.Text.Trim();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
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
