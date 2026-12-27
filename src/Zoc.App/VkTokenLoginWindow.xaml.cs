using System.Windows;
using System.Windows.Input;

namespace Zoc.App;

public partial class VkTokenLoginWindow : Window
{
    public VkTokenLoginWindow()
    {
        InitializeComponent();
        ContentRendered += (_, _) => LoginBox.Focus();
    }

    public string Login => LoginBox.Text.Trim();

    public string Password => PasswordInputBox.Password;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LoginBox.Text) || string.IsNullOrEmpty(PasswordInputBox.Password))
        {
            ErrorText.Text = "Введите логин и пароль VK.";
            ErrorText.Visibility = Visibility.Visible;
            if (string.IsNullOrWhiteSpace(LoginBox.Text))
            {
                LoginBox.Focus();
            }
            else
            {
                PasswordInputBox.Focus();
            }

            return;
        }

        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
