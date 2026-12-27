using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App;

public sealed record GameServiceEditResult(
    string Name,
    string Mode,
    List<GameAddressRecord> Addresses);

public partial class GameServiceEditorWindow : Window
{
    private readonly ObservableCollection<GameAddressEditItem> _addresses = new();
    private readonly List<GameAddressEditItem> _snapshot = new();
    private readonly bool _allowName;
    private readonly string _initialName;
    private readonly string _initialMode;
    private string _mode;

    public GameServiceEditorWindow(
        string title,
        string subtitle,
        string name,
        bool allowName,
        string mode,
        IReadOnlyList<GameAddressRecord> addresses,
        bool addMode)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);

        _allowName = allowName;
        _initialName = name;
        _initialMode = mode == "исключение" ? "исключение" : "обход";
        _mode = _initialMode;

        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        NameBox.Text = name;
        NameBox.IsReadOnly = !allowName;
        NameBox.Opacity = allowName ? 1 : 0.65;
        NameModePanel.Visibility = allowName ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Content = addMode ? "Добавить" : "Сохранить";
        RevertButton.Visibility = addMode ? Visibility.Collapsed : Visibility.Visible;

        foreach (var address in addresses)
        {
            _addresses.Add(new GameAddressEditItem(address.Value, address.Automatic, address.Source));
        }

        foreach (var item in _addresses)
        {
            _snapshot.Add(new GameAddressEditItem(item.Value, item.Automatic, item.Source));
        }

        AddressList.ItemsSource = _addresses;
        UpdateModeButtons();
        UpdateStatus(0, 0);
    }

    public GameServiceEditResult? Result { get; private set; }

    public string SearchQuery => string.IsNullOrWhiteSpace(NameBox.Text) ? _initialName : NameBox.Text.Trim();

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
    }

    private void ModeInclude_Click(object sender, RoutedEventArgs e)
    {
        _mode = "обход";
        UpdateModeButtons();
    }

    private void ModeExclude_Click(object sender, RoutedEventArgs e)
    {
        _mode = "исключение";
        UpdateModeButtons();
    }

    private void UpdateModeButtons()
    {
        ModeIncludeButton.Style = (Style)FindResource(
            _mode == "обход" ? "AccentButton" : "GhostButton");
        ModeExcludeButton.Style = (Style)FindResource(
            _mode == "исключение" ? "AccentButton" : "GhostButton");
    }

    private void AddAddress_Click(object sender, RoutedEventArgs e)
    {
        ClearValidation();
        var item = new GameAddressEditItem(string.Empty, false, "вручную");
        _addresses.Add(item);
        Dispatcher.BeginInvoke(new Action(() => FocusItem(item)), DispatcherPriority.Background);
        UpdateStatus(0, 0);
    }

    private void FocusItem(GameAddressEditItem item)
    {
        if (AddressList.ItemContainerGenerator.ContainerFromItem(item) is not ContentPresenter presenter)
        {
            return;
        }

        var box = FindVisualChild<TextBox>(presenter);
        box?.Focus();
    }

    private void PasteAddress_Click(object sender, RoutedEventArgs e)
    {
        if (!Clipboard.ContainsText())
        {
            StatusText.Text = "Буфер обмена пуст.";
            return;
        }

        ClearValidation();
        var text = Clipboard.GetText();
        var added = 0;
        foreach (var raw in text.Split('\n'))
        {
            var value = raw.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (value.Contains(','))
            {
                value = value.Split(',')[0].Trim();
            }

            if (value.Length == 0
                || _addresses.Any(item => item.Value.Equals(value, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _addresses.Add(new GameAddressEditItem(value, false, "вручную"));
            added++;
        }

        UpdateStatus(0, 0);
        StatusText.Text = added > 0
            ? $"Вставлено адресов: {added}."
            : "Новых адресов в буфере не найдено.";
    }

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        var text = string.Join(Environment.NewLine, _addresses
            .Select(item => item.Value.Trim())
            .Where(value => value.Length > 0));
        if (text.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(text);
            StatusText.Text = $"Скопировано адресов: {text.Split('\n').Length}.";
        }
        catch (Exception)
        {
            StatusText.Text = "Не удалось скопировать в буфер обмена.";
        }
    }

    private void RemoveAddress_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: GameAddressEditItem item })
        {
            _addresses.Remove(item);
            ClearValidation();
            UpdateStatus(0, 0);
        }
    }

    private void CheckDuplicates_Click(object sender, RoutedEventArgs e)
    {
        var (_, duplicates) = Validate(mark: true);
        if (duplicates == 0)
        {
            ShowValidation("Дублей нет — все адреса уникальны.", "SuccessBrush");
        }
        else
        {
            ShowValidation($"Дублей: {duplicates}. Подсвечены жёлтой рамкой.", "WarningBrush");
            ScrollToFirstProblem();
        }
    }

    private void CheckInvalid_Click(object sender, RoutedEventArgs e)
    {
        var (invalid, duplicates) = Validate(mark: true);
        if (invalid > 0)
        {
            ShowValidation(
                $"Ошибок: {invalid}. Подсвечены красной рамкой — исправьте или удалите.",
                "DangerBrush");
            ScrollToFirstProblem();
        }
        else if (duplicates > 0)
        {
            ShowValidation($"Ошибочных адресов нет. Дублей: {duplicates}.", "WarningBrush");
            ScrollToFirstProblem();
        }
        else
        {
            ShowValidation("Ошибочных адресов нет — все записи корректны.", "SuccessBrush");
        }
    }

    private void ShowValidation(string message, string brushKey)
    {
        ValidationText.Text = message;
        ValidationText.Foreground = ThemeBrushes.Get(brushKey);
        ValidationText.Visibility = Visibility.Visible;
    }

    private void ClearValidation()
    {
        ValidationText.Visibility = Visibility.Collapsed;
        foreach (var item in _addresses)
        {
            item.IsInvalid = false;
            item.IsDuplicate = false;
        }
    }

    private void ScrollToFirstProblem()
    {
        var item = _addresses.FirstOrDefault(entry => entry.IsInvalid || entry.IsDuplicate);
        if (item is null)
        {
            return;
        }

        AddressList.UpdateLayout();
        if (AddressList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement container)
        {
            container.BringIntoView();
        }
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        _addresses.Clear();
        foreach (var item in _snapshot)
        {
            _addresses.Add(new GameAddressEditItem(item.Value, item.Automatic, item.Source));
        }

        NameBox.Text = _initialName;
        _mode = _initialMode;
        UpdateModeButtons();
        ClearValidation();
        UpdateStatus(0, 0);
        StatusText.Text = "Изменения откатились к состоянию при открытии окна.";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var (invalid, duplicates) = Validate(mark: true);
        if (invalid > 0)
        {
            ShowValidation(
                $"Нельзя сохранить: ошибок {invalid}. Исправьте или удалите подсвеченные адреса.",
                "DangerBrush");
            ScrollToFirstProblem();
            StatusText.Text = $"Нельзя сохранить: ошибок {invalid}. Исправьте подсвеченные адреса.";
            ZocMessageBox.Show(
                "Исправьте или удалите подсвеченные адреса: пустые и некорректные записи.",
                "Проверка адресов",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (duplicates > 0)
        {
            var answer = ZocMessageBox.Show(
                $"Найдено дублей: {duplicates}. Сохранить список как есть?",
                "Проверка адресов",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                ShowValidation($"Дублей: {duplicates}. Сохранение отменено.", "WarningBrush");
                return;
            }
        }

        var name = NameBox.Text.Trim();
        if (_allowName && name.Length == 0)
        {
            StatusText.Text = "Укажите название записи.";
            return;
        }

        var list = _addresses
            .Select(item => new GameAddressRecord
            {
                Value = item.Value.Trim(),
                Automatic = item.Automatic,
                Source = item.Source,
            })
            .Where(item => item.Value.Length > 0)
            .ToList();

        Result = new GameServiceEditResult(name, _mode, list);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private (int Invalid, int Duplicates) Validate(bool mark)
    {
        foreach (var item in _addresses)
        {
            item.IsInvalid = false;
            item.IsDuplicate = false;
        }

        var groups = _addresses
            .Select(item => (Item: item, Value: AddressService.Normalize(item.Value).ToLowerInvariant()))
            .Where(pair => pair.Value.Length > 0)
            .GroupBy(pair => pair.Value)
            .Where(group => group.Count() > 1)
            .ToList();

        if (mark)
        {
            foreach (var group in groups)
            {
                foreach (var pair in group)
                {
                    pair.Item.IsDuplicate = true;
                }
            }
        }

        var invalid = 0;
        foreach (var item in _addresses)
        {
            var value = AddressService.Normalize(item.Value);
            if (AddressService.Classify(value) == "invalid")
            {
                invalid++;
                if (mark)
                {
                    item.IsInvalid = true;
                }
            }
        }

        var duplicates = groups.Sum(group => group.Count());
        UpdateStatus(invalid, duplicates);
        return (invalid, duplicates);
    }

    private void UpdateStatus(int invalid, int duplicates)
    {
        var automatic = _addresses.Count(item => item.Automatic);
        var manual = _addresses.Count - automatic;
        var total = _addresses.Count;
        var suffix = invalid > 0 || duplicates > 0
            ? $" · ошибок {invalid} · дублей {duplicates}"
            : string.Empty;
        StatusText.Text = $"Всего адресов: {total} · автоматических {automatic} · вручную {manual}{suffix}.";
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string source })
        {
            return;
        }

        var query = SearchQuery;
        var url = source switch
        {
            "github" => "https://github.com/search?q=" + Uri.EscapeDataString(query + " domains") + "&type=repositories",
            "steam" => "https://store.steampowered.com/search/?term=" + Uri.EscapeDataString(query),
            "playground" => "https://www.playground.ru/search?q=" + Uri.EscapeDataString(query),
            "vk" => "https://vk.com/search?c%5Bq%5D=" + Uri.EscapeDataString(query) + "&c%5Bsection%5D=auto",
            "google" => "https://www.google.com/search?q=" + Uri.EscapeDataString(query + " домены для обхода"),
            "deepseek" => "https://chat.deepseek.com/",
            _ => "https://www.google.com/search?q=" + Uri.EscapeDataString(query),
        };

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось открыть браузер: " + ex.Message;
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
