using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Zoc.App.Input;
using Zoc.App.Native;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.Wheel;

/// <summary>
/// Wires the global drag gesture to the wheel: holding the left mouse button and tapping Shift, Ctrl
/// or Alt opens the matching wheel; releasing the button over a slice runs it.
/// </summary>
public sealed class ConverterWheelController : IDisposable
{
    /// <summary>Уведомление от настроек: круговое меню включили/выключили.</summary>
    public static event Action? EnabledSettingChanged;

    public static void NotifyEnabledChanged() => EnabledSettingChanged?.Invoke();

    private readonly AppSettings _settings;
    private readonly ConverterToolLocator _tools = ConverterToolLocator.Shared;
    private readonly Journal _journal;
    private readonly GlobalInput _input;
    private readonly ConverterOperationRunner _runner;
    private ConverterWheelWindow? _wheel;

    public ConverterWheelController(AppSettings settings, Journal journal)
    {
        _settings = settings;
        _journal = journal;
        _input = new GlobalInput(Application.Current.Dispatcher);
        _runner = new ConverterOperationRunner(settings, _tools, journal);

        _input.IsWheelKey = key => _settings.Converter.Enabled && WheelFor(key) is not null;
        _input.WheelOriginAllowed = point => ExplorerSelection.IsExplorerAt(point);
        _input.HotkeyTapped += OnHotkeyTapped;
        _input.AltTabReplayed += OnAltTabReplayed;
        _input.MouseMoved += OnMouseMoved;
        _input.LeftButtonUp += OnLeftButtonUp;
        _input.MouseDown += OnMouseDown;
        _input.EscapePressed += OnEscape;
        EnabledSettingChanged += OnEnabledSettingChanged;
    }

    public bool Installed { get; private set; }

    public void Start()
    {
        // Глобальные хуки нужны только при включённом круговом меню:
        // иначе они обрабатывали бы каждое движение мыши во всей системе впустую.
        if (_settings.Converter.Enabled)
        {
            StartInput();
        }
    }

    private void OnEnabledSettingChanged()
    {
        if (_settings.Converter.Enabled)
        {
            StartInput();
        }
        else
        {
            StopInput();
        }
    }

    private void StartInput()
    {
        if (Installed)
        {
            return;
        }

        try
        {
            _input.Start();
            Installed = true;
            _journal.Muted("Круговое меню: глобальные жесты подключены.");
        }
        catch (Exception ex)
        {
            Installed = false;
            _journal.Warn("Круговое меню: не удалось установить обработчики — " + ex.Message);
        }
    }

    private void StopInput()
    {
        if (!Installed)
        {
            return;
        }

        _wheel?.Finish();
        _wheel = null;
        _input.Dispose();
        Installed = false;
    }

    public void Dispose()
    {
        EnabledSettingChanged -= OnEnabledSettingChanged;
        _input.HotkeyTapped -= OnHotkeyTapped;
        _input.AltTabReplayed -= OnAltTabReplayed;
        _input.MouseMoved -= OnMouseMoved;
        _input.LeftButtonUp -= OnLeftButtonUp;
        _input.MouseDown -= OnMouseDown;
        _input.EscapePressed -= OnEscape;
        StopInput();
    }

    private void OnHotkeyTapped(uint virtualKey)
    {
        try
        {
            OnHotkeyTappedCore(virtualKey);
        }
        catch (Exception ex)
        {
            _journal.Warn("Круговое меню: " + ex.Message);
        }
    }

    private void OnHotkeyTappedCore(uint virtualKey)
    {
        if (!_settings.Converter.Enabled)
        {
            return;
        }

        var kind = WheelFor(virtualKey);
        if (kind is null)
        {
            return;
        }

        if (_wheel is { IsFinished: false } open)
        {
            open.SwitchTo(kind.Value);
            return;
        }

        if (!_input.IsDragging)
        {
            return;
        }

        var point = _input.DownAt;

        // Круговое меню работает только в Проводнике и на рабочем столе.
        // Проверяем и источник перетаскивания, и текущее положение курсора:
        // иначе меню могло открыться поверх игры/чужого окна. Окно drag-image
        // тоже принадлежит explorer.exe, поэтому проверка по процессу не
        // ломает перетаскивание.
        if (!ExplorerSelection.IsExplorerAt(point)
            || (!ExplorerSelection.IsExplorerAt(_input.Cursor)
                && !ExplorerSelection.IsExplorerProcessAt(_input.Cursor)))
        {
            return;
        }

        var downWindow = _input.DownWindow;
        var paths = ExplorerSelection.AtWindow(downWindow);
        // Виртуальные элементы (ZIP, поиск, письма) не имеют реального пути —
        // для них оставляем OLE-ветку ниже.
        if (paths.Count > 0)
        {
            paths = paths
                .Where(path => File.Exists(path) || Directory.Exists(path))
                .ToList();
        }

        var itemAtPoint = ExplorerSelection.IsFileItemAtPoint(point);
        if (paths.Count > 0)
        {
            // Do not open the wheel for a selection rectangle or a click on an
            // empty area: the pointer must be over a file/folder item. When UIA
            // is unavailable (null), fall back to the selection path.
            if (itemAtPoint == false)
            {
                return;
            }
        }
        else
        {
            // Виртуальные элементы Проводника (архивы, письма) не имеют пути;
            // даём OLE заполнить меню. Вне Проводника сюда уже не попадём.
            if (itemAtPoint != true)
            {
                return;
            }

            var external = Open(kind.Value, Array.Empty<string>(), _input.Cursor);
            _ = CloseExternalIfEmptyAsync(external);
            return;
        }

        if (kind != ConverterWheelKind.Actions && paths.Count > 1)
        {
            var group = ConverterWheelContent.GroupFor(paths[0]);
            paths = paths
                .Where(path => string.Equals(
                    ConverterWheelContent.GroupFor(path),
                    group,
                    StringComparison.Ordinal))
                .ToList();
        }

        Open(kind.Value, paths, _input.Cursor);
    }

    private static async Task CloseExternalIfEmptyAsync(ConverterWheelWindow window)
    {
        await Task.Delay(1600).ConfigureAwait(true);
        if (window.IsFinished)
        {
            return;
        }

        window.SetLoading(false);
        if (!window.HasItems)
        {
            window.Finish();
        }
    }

    private void OnMouseMoved(Win32.POINT point)
    {
        _wheel?.UpdateCursor(point);
    }

    private void OnAltTabReplayed()
    {
        _wheel?.Finish();
    }

    private void OnLeftButtonUp(Win32.POINT point)
    {
        if (_wheel is { IsFinished: false } wheel)
        {
            wheel.TryComplete(point);
        }
    }

    private void OnMouseDown(Win32.POINT point)
    {
        if (_wheel is { IsFinished: false } wheel && !wheel.Contains(point))
        {
            wheel.Finish();
        }
    }

    private void OnEscape()
    {
        _wheel?.Finish();
    }

    private ConverterWheelKind? WheelFor(uint virtualKey)
    {
        if (Matches(_settings.Converter.ConvertKey, virtualKey))
        {
            return ConverterWheelKind.Convert;
        }

        if (Matches(_settings.Converter.ToolsKey, virtualKey))
        {
            return ConverterWheelKind.Tools;
        }

        if (Matches(_settings.Converter.ActionsKey, virtualKey))
        {
            return ConverterWheelKind.Actions;
        }

        return null;
    }

    private static bool Matches(string? configured, uint virtualKey) =>
        WheelHotkey.TryParse(configured, out var parsed) && parsed == virtualKey;

    private ConverterWheelWindow Open(
        ConverterWheelKind kind,
        IReadOnlyList<string> paths,
        Win32.POINT at)
    {
        _wheel?.Finish();
        var window = new ConverterWheelWindow(
            kind,
            _settings,
            paths,
            (id, items) => _ = _runner.RunAsync(id, items));
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_wheel, window))
            {
                _wheel = null;
            }
        };
        _wheel = window;
        window.ShowAt(at);
        return window;
    }
}
