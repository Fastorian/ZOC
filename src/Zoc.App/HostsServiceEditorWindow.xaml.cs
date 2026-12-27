using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App;

public sealed record HostsServiceEditResult(string Name, string Note, List<string> Domains);

public partial class HostsServiceEditorWindow : Window
{
    private readonly string _initialName;
    private readonly string _initialNote;
    private readonly string _initialDomains;

    public HostsServiceEditorWindow(
        string title,
        string name,
        string note,
        IReadOnlyList<string> domains)
    {
        InitializeComponent();
        WindowAnimations.Enable(this);
        TitleText.Text = title;
        _initialName = name;
        _initialNote = note;
        _initialDomains = string.Join(Environment.NewLine, domains);
        NameBox.Text = name;
        NoteBox.Text = note;
        DomainsBox.Text = _initialDomains;
        UpdateStatus(domains.Count, 0, 0);
    }

    public HostsServiceEditResult? Result { get; private set; }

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

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        var (valid, invalid, duplicates) = ParseDomains();
        if (invalid.Count > 0)
        {
            StatusText.Foreground = ThemeBrushes.Get("DangerBrush");
            StatusText.Text = "Ошибочные записи: " + string.Join(", ", invalid.Take(5))
                              + (invalid.Count > 5 ? "…" : string.Empty);
            return;
        }

        StatusText.Foreground = ThemeBrushes.Get(duplicates > 0 ? "WarningBrush" : "SuccessBrush");
        StatusText.Text = duplicates > 0
            ? $"Доменов: {valid.Count}, дублей: {duplicates}. Дубли будут удалены при сохранении."
            : $"Все домены корректны: {valid.Count}.";
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        NameBox.Text = _initialName;
        NoteBox.Text = _initialNote;
        DomainsBox.Text = _initialDomains;
        UpdateStatus(_initialDomains.Split('\n').Length, 0, 0);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Foreground = ThemeBrushes.Get("DangerBrush");
            StatusText.Text = "Укажите название сервиса.";
            return;
        }

        var (valid, invalid, _) = ParseDomains();
        if (valid.Count == 0)
        {
            StatusText.Foreground = ThemeBrushes.Get("DangerBrush");
            StatusText.Text = "Укажите хотя бы один домен.";
            return;
        }

        if (invalid.Count > 0)
        {
            StatusText.Foreground = ThemeBrushes.Get("DangerBrush");
            StatusText.Text = "Исправьте ошибочные домены: " + string.Join(", ", invalid.Take(5));
            return;
        }

        Result = new HostsServiceEditResult(name, NoteBox.Text.Trim(), valid);
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private (List<string> Valid, List<string> Invalid, int Duplicates) ParseDomains()
    {
        var valid = new List<string>();
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;

        foreach (var raw in DomainsBox.Text.Split(
                     ['\r', '\n', ',', ';'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var value = AddressService.Normalize(raw);
            if (value.Length == 0)
            {
                continue;
            }

            if (AddressService.Classify(value) != "domain")
            {
                invalid.Add(value);
                continue;
            }

            if (!seen.Add(value))
            {
                duplicates++;
                continue;
            }

            valid.Add(value);
        }

        return (valid, invalid, duplicates);
    }

    private void UpdateStatus(int count, int invalid, int duplicates)
    {
        StatusText.Foreground = ThemeBrushes.Get(invalid > 0 ? "DangerBrush" : "MutedBrush");
        StatusText.Text = $"Доменов: {count}"
                          + (invalid > 0 ? $" · ошибок: {invalid}" : string.Empty)
                          + (duplicates > 0 ? $" · дублей: {duplicates}" : string.Empty);
    }
}
