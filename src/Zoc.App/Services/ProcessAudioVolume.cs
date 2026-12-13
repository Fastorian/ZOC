using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NAudio.CoreAudioApi;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Громкость приложения в микшере Windows. Windows создаёт отдельные
/// аудиосессии при смене трека, и новая сессия может стартовать с 100%.
/// Поэтому запоминаем громкость пользователя и применяем её ко всем
/// сессиям процесса, включая только что созданные.
/// </summary>
public static class ProcessAudioVolume
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, int> LastVolumes =
        new(StringComparer.OrdinalIgnoreCase);

    public static void RestoreIfNeeded(AppSettings settings) => Synchronize(settings);

    public static void Capture(AppSettings settings) => Synchronize(settings);

    public static void Synchronize(AppSettings settings)
    {
        try
        {
            var desired = Math.Clamp(settings.SystemVolume, 0, 100);
            var userChanged = false;
            var changedTo = desired;

            var processId = (uint)Environment.ProcessId;
            WithSessions(sessions =>
            {
                var entries = new List<(AudioSessionControl Session, string Id, int Volume)>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < sessions.Count; i++)
                {
                    AudioSessionControl session;
                    try
                    {
                        session = sessions[i];
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    try
                    {
                        if (session.GetProcessID != processId)
                        {
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    try
                    {
                        if (session.State.ToString().Contains(
                                "Expired",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }
                    catch (Exception)
                    {
                        // Состояние недоступно — пробуем обработать сессию.
                    }

                    var id = SessionId(session, i);
                    if (string.IsNullOrWhiteSpace(id) || !seen.Add(id))
                    {
                        continue;
                    }

                    var volume = TryVolumePercent(session);
                    if (volume is null)
                    {
                        // Не смогли прочитать громкость — не считаем это
                        // пользовательским изменением и не трогаем сессию.
                        continue;
                    }

                    entries.Add((session, id, volume.Value));
                }

                // Сначала отличаем изменение пользователя от новой сессии.
                foreach (var entry in entries)
                {
                    lock (Gate)
                    {
                        if (LastVolumes.TryGetValue(entry.Id, out var last)
                            && Math.Abs(entry.Volume - last) >= 2)
                        {
                            changedTo = entry.Volume;
                            userChanged = true;
                        }
                    }
                }

                if (userChanged && settings.SystemVolume != changedTo)
                {
                    settings.SystemVolume = changedTo;
                    SettingsStore.Save(settings);
                }

                var target = userChanged ? changedTo : settings.SystemVolume;
                target = Math.Clamp(target, 0, 100);

                // Применяем целевую громкость ко всем сессиям, особенно к новым.
                foreach (var entry in entries)
                {
                    var current = TryVolumePercent(entry.Session);
                    if (current is null)
                    {
                        lock (Gate)
                        {
                            LastVolumes.Remove(entry.Id);
                        }

                        continue;
                    }

                    var known = false;
                    lock (Gate)
                    {
                        known = LastVolumes.ContainsKey(entry.Id);
                    }

                    if (!known || Math.Abs(current.Value - target) >= 1)
                    {
                        try
                        {
                            entry.Session.SimpleAudioVolume.Volume = target / 100f;
                        }
                        catch (Exception)
                        {
                            // Сессия уже завершилась.
                        }
                    }

                    // Запоминаем фактическое значение, а не желаемое: если запись
                    // не удалась, следующий тик не примет это за действие пользователя.
                    var actual = TryVolumePercent(entry.Session);
                    lock (Gate)
                    {
                        if (actual is null)
                        {
                            LastVolumes.Remove(entry.Id);
                        }
                        else
                        {
                            LastVolumes[entry.Id] = actual.Value;
                        }
                    }
                }

                lock (Gate)
                {
                    foreach (var stale in LastVolumes.Keys
                                 .Where(key => !seen.Contains(key))
                                 .ToList())
                    {
                        LastVolumes.Remove(stale);
                    }
                }
            });
        }
        catch (Exception)
        {
            // Микшер может быть недоступен: не мешаем воспроизведению.
        }
    }

    private static string SessionId(AudioSessionControl session, int index)
    {
        try
        {
            var instance = session.GetSessionInstanceIdentifier;
            if (!string.IsNullOrWhiteSpace(instance))
            {
                return instance;
            }
        }
        catch (Exception)
        {
            // Пробуем менее точный идентификатор.
        }

        try
        {
            var identifier = session.GetSessionIdentifier;
            if (!string.IsNullOrWhiteSpace(identifier))
            {
                return identifier + ":" + index;
            }
        }
        catch (Exception)
        {
            // Ниже используем PID и индекс.
        }

        try
        {
            return session.GetProcessID.ToString() + ":" + index;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static int? TryVolumePercent(AudioSessionControl session)
    {
        try
        {
            return (int)Math.Round(
                Math.Clamp(session.SimpleAudioVolume.Volume, 0f, 1f) * 100);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WithSessions(Action<SessionCollection> action)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        action(device.AudioSessionManager.Sessions);
    }
}
