using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Zoc.App.ViewModels;

/// <summary>
/// ObservableCollection с пакетной заменой содержимого одним Reset-уведомлением.
/// Нужна для быстрых переключений сервисов и обновлений больших списков треков
/// без тысяч промежуточных перестроек ListBox.
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        var snapshot = items as IReadOnlyList<T> ?? new List<T>(items);
        Items.Clear();
        for (var i = 0; i < snapshot.Count; i++)
        {
            Items.Add(snapshot[i]);
        }

        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
