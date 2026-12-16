using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace ShmViewer.ViewModels;

/// <summary>항목을 한꺼번에 바꿀 때 알림을 한 번(Reset)만 보내는 컬렉션. 수만 줄을 넣어도 화면이 멈추지 않는다.</summary>
public sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
