using System;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;

namespace Zoc.App;

public partial class HotkeyCaptureWindow : Window
{
    public HotkeyCaptureWindow(string current)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        PreviewText.Text = string.IsNullOrWhiteSpace(current) ? "Нажмите комбинацию…" : current;
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
            Keyboard.Focus(this);
        };
    }

    public string Result { get; private set; } = string.Empty;
    private string _pending = string.Empty;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
            return;
        }

        if (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None && _pending.Length > 0)
        {
            Apply();
            e.Handled = true;
            return;
        }

        if (IsModifier(key))
        {
            PreviewText.Text = BuildModifiers(Keyboard.Modifiers) + "…";
            HintText.Visibility = Visibility.Collapsed;
            e.Handled = true;
            return;
        }

        var keyName = KeyName(key);
        if (keyName is null)
        {
            e.Handled = true;
            return;
        }

        var modifiers = BuildModifiers(Keyboard.Modifiers);
        _pending = modifiers.Length > 0 ? $"{modifiers}{keyName}" : keyName;
        PreviewText.Text = _pending;
        HintText.Visibility = Visibility.Collapsed;
        ApplyButton.IsEnabled = true;
        e.Handled = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Apply();

    private void Apply()
    {
        if (_pending.Length == 0)
        {
            return;
        }

        Result = _pending;
        DialogResult = true;
        Close();
    }

    private static bool IsModifier(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    private static string BuildModifiers(ModifierKeys modifiers)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            parts.Add("Ctrl");
        }

        if (modifiers.HasFlag(ModifierKeys.Alt))
        {
            parts.Add("Alt");
        }

        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            parts.Add("Shift");
        }

        if (modifiers.HasFlag(ModifierKeys.Windows))
        {
            parts.Add("Win");
        }

        return parts.Count == 0 ? string.Empty : string.Join("+", parts) + "+";
    }

    private static string? KeyName(Key key)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return key.ToString();
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((int)(key - Key.D0)).ToString();
        }

        if (key is >= Key.NumPad0 and <= Key.NumPad9)
        {
            return "Num" + (int)(key - Key.NumPad0);
        }

        if (key is >= Key.F1 and <= Key.F24)
        {
            return key.ToString();
        }

        return key switch
        {
            Key.Space => "Space",
            Key.Tab => "Tab",
            Key.Enter => "Enter",
            Key.Escape => "Esc",
            Key.Home => "Home",
            Key.End => "End",
            Key.Insert => "Insert",
            Key.Delete => "Delete",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.OemPlus => "Plus",
            Key.OemMinus => "Minus",
            Key.OemComma => "Comma",
            Key.OemPeriod => "Period",
            Key.OemQuestion => "Slash",
            Key.OemSemicolon => "Semicolon",
            Key.OemQuotes => "Quote",
            Key.OemOpenBrackets => "BracketLeft",
            Key.OemCloseBrackets => "BracketRight",
            Key.OemPipe => "Backslash",
            Key.OemTilde => "Tilde",
            _ => null,
        };
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
