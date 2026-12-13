using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Zoc.App.Native;

namespace Zoc.App.Services;

/// <summary>
/// Reads the files selected in a Windows Explorer window. This lets the wheel know what is being
/// dragged even when ZOC runs elevated: Windows blocks OLE drop from a lower-integrity Explorer into
/// an elevated window, but the selection can still be read through the shell COM object.
/// </summary>
public static class ExplorerSelection
{
    public static IReadOnlyList<string> AtPoint(Win32.POINT point)
    {
        try
        {
            return AtWindow(Win32.WindowFromPoint(point));
        }
        catch (Exception)
        {
            // Shell integration must never break the gesture.
        }

        return Array.Empty<string>();
    }

    public static IReadOnlyList<string> AtWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return Array.Empty<string>();
        }

        try
        {
            var root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
            if (root == IntPtr.Zero)
            {
                root = hwnd;
            }

            var selected = FromWindow(root);
            if (selected.Count > 0)
            {
                return selected;
            }

            if (IsDesktopClass(root))
            {
                return FromDesktopAutomation(root);
            }
        }
        catch (Exception)
        {
            // Shell integration must never break the gesture.
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// True/false when UIA can tell whether the point is over a file/folder item;
    /// null when UIA is unavailable (the caller may fall back to the selection path).
    /// </summary>
    public static bool? IsFileItemAtPoint(Win32.POINT point)
    {
        try
        {
            var element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
            for (var current = element;
                 current is not null;
                 current = TreeWalker.ControlViewWalker.GetParent(current))
            {
                var type = current.Current.ControlType;
                if (type == ControlType.ListItem || type == ControlType.DataItem)
                {
                    return true;
                }

                if (current.Current.ClassName is "CabinetWClass" or "Progman" or "WorkerW")
                {
                    return false;
                }
            }

            return false;
        }
        catch (Exception)
        {
            // UIA is unavailable; the selection path can still work.
            return null;
        }
    }

    private static string? ResolveDesktopPath(string name)
    {
        foreach (var directory in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                 })
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                continue;
            }

            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var fileName = Path.GetFileName(entry);
                    if (string.Equals(fileName, name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(
                            Path.GetFileNameWithoutExtension(fileName),
                            name,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return entry;
                    }
                }
            }
            catch (Exception)
            {
                // The desktop folder can be unavailable.
            }
        }

        return null;
    }

    private static bool IsDesktopClass(IntPtr root)
    {
        try
        {
            var name = new StringBuilder(64);
            if (Win32.GetClassName(root, name, name.Capacity) == 0)
            {
                return false;
            }

            return name.ToString() is "Progman" or "WorkerW";
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> FromDesktopAutomation(IntPtr root)
    {
        var paths = new List<string>();
        var view = Win32.FindWindowEx(root, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (view == IntPtr.Zero)
        {
            view = Win32.FindWindowEx(root, IntPtr.Zero, "WorkerW", null);
            if (view != IntPtr.Zero)
            {
                view = Win32.FindWindowEx(view, IntPtr.Zero, "SHELLDLL_DefView", null);
            }
        }

        var list = view == IntPtr.Zero
            ? IntPtr.Zero
            : Win32.FindWindowEx(view, IntPtr.Zero, "SysListView32", null);
        if (list == IntPtr.Zero)
        {
            list = view;
        }

        if (list == IntPtr.Zero)
        {
            return paths;
        }

        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var element = AutomationElement.FromHandle(list);
            var items = element.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(
                    AutomationElement.ControlTypeProperty,
                    ControlType.ListItem));
            foreach (AutomationElement item in items)
            {
                try
                {
                    var pattern = item.GetCurrentPattern(SelectionItemPattern.Pattern)
                        as SelectionItemPattern;
                    if (pattern?.Current.IsSelected != true)
                    {
                        continue;
                    }

                    var name = item.Current.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        var resolved = ResolveDesktopPath(name);
                        if (resolved is not null)
                        {
                            paths.Add(resolved);
                        }
                    }
                }
                catch (Exception)
                {
                    // Items can disappear while enumerating.
                }
            }
        }
        catch (Exception)
        {
            // UI Automation is unavailable.
        }

        return paths;
    }

    /// <summary>True when the point is over the Windows desktop.</summary>
    public static bool IsDesktopAt(Win32.POINT point)
    {
        try
        {
            var hwnd = Win32.WindowFromPoint(point);
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
            if (root == IntPtr.Zero)
            {
                root = hwnd;
            }

            var name = new StringBuilder(64);
            if (Win32.GetClassName(root, name, name.Capacity) == 0)
            {
                return false;
            }

            return name.ToString() is "Progman" or "WorkerW";
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>True when the point is over an Explorer window or the desktop.</summary>
    public static bool IsExplorerAt(Win32.POINT point)
    {
        try
        {
            var hwnd = Win32.WindowFromPoint(point);
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
            if (root == IntPtr.Zero)
            {
                root = hwnd;
            }

            var name = new StringBuilder(64);
            if (Win32.GetClassName(root, name, name.Capacity) == 0)
            {
                return false;
            }

            var className = name.ToString();
            return className is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW"
                   && IsExplorerProcess(root);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the point belongs to Explorer or the shell. The OLE drag image is owned by
    /// explorer.exe too, so this keeps the wheel working while a file is being dragged, without
    /// allowing it over games or other applications.
    /// </summary>
    public static bool IsExplorerProcessAt(Win32.POINT point)
    {
        try
        {
            var hwnd = Win32.WindowFromPoint(point);
            if (hwnd == IntPtr.Zero)
            {
                return false;
            }

            var root = Win32.GetAncestor(hwnd, Win32.GA_ROOT);
            if (root == IntPtr.Zero)
            {
                root = hwnd;
            }

            var name = new StringBuilder(64);
            if (Win32.GetClassName(root, name, name.Capacity) == 0)
            {
                return false;
            }

            if (name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            {
                return false;
            }

            return IsExplorerProcess(hwnd);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsExplorerProcess(IntPtr hwnd)
    {
        try
        {
            Win32.GetWindowThreadProcessId(hwnd, out var processId);
            if (processId == 0)
            {
                return false;
            }

            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            return string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> FromWindow(IntPtr hwnd)
    {
        var paths = new List<string>();
        object? shell = null;
        try
        {
            // Fixed CLSID for Shell.Application; avoids a user-writable ProgID hijack in elevated ZOC.
            var shellType = Type.GetTypeFromCLSID(new Guid("13709620-C279-11CE-A49E-444553540000"));
            if (shellType is null)
            {
                return paths;
            }

            shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return paths;
            }

            dynamic windows = ((dynamic)shell).Windows();
            var count = Convert.ToInt32(windows.Count);
            for (var i = 0; i < count; i++)
            {
                dynamic? window = null;
                try
                {
                    window = windows.Item(i);
                    if (window is null)
                    {
                        continue;
                    }

                    var windowHandle = new IntPtr(Convert.ToInt64(window.HWND));
                    if (windowHandle != hwnd)
                    {
                        continue;
                    }

                    dynamic document = window.Document;
                    dynamic? items = null;
                    try
                    {
                        items = document.SelectedItems();
                        AddItems(items, paths);
                    }
                    catch (Exception)
                    {
                        // Some Explorer surfaces do not expose selected items.
                    }

                    if (paths.Count == 0)
                    {
                        try
                        {
                            dynamic focused = document.FocusedItem;
                            AddPath(focused, paths);
                        }
                        catch (Exception)
                        {
                            // No focused item.
                        }
                    }

                    break;
                }
                catch (Exception)
                {
                    // The shell window disappeared while enumerating.
                }
                finally
                {
                    Release(window);
                }
            }

            Release(windows);
        }
        catch (Exception)
        {
            // Shell COM is unavailable or the window is not an Explorer window.
        }
        finally
        {
            Release(shell);
        }

        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void AddItems(dynamic items, List<string> paths)
    {
        var count = Convert.ToInt32(items.Count);
        for (var index = 0; index < count; index++)
        {
            dynamic? item = null;
            try
            {
                item = items.Item(index);
                AddPath(item, paths);
            }
            catch (Exception)
            {
                // Skip items that vanished.
            }
            finally
            {
                Release(item);
            }
        }
    }

    private static void AddPath(dynamic? item, List<string> paths)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            var path = Convert.ToString(item.Path) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(path))
            {
                paths.Add(path);
            }
        }
        catch (Exception)
        {
            // Some virtual items have no file-system path.
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try
            {
                Marshal.ReleaseComObject(value);
            }
            catch (Exception)
            {
                // Already released.
            }
        }
    }
}
