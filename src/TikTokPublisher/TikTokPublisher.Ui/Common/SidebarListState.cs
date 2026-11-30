using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace TikTokPublisher.Ui.Common;

public sealed class SidebarListState(ListBox list)
{
    private Vector? _offset;
    private bool _restoring;

    public void CaptureScroll()
    {
        if (!_restoring && list.IsEffectivelyVisible && list.FindDescendantOfType<ScrollViewer>() is { } scroll)
            _offset = scroll.Offset;
    }

    public void RestoreScroll()
    {
        if (_restoring || _offset is not { } offset)
            return;
        _restoring = true;
        Dispatcher.UIThread.Post(() =>
        {
            _restoring = false;
            if (list.IsEffectivelyVisible && list.FindDescendantOfType<ScrollViewer>() is { } scroll)
                scroll.Offset = offset;
        }, DispatcherPriority.Background);
    }

    public static void UpdateRows<T>(ObservableCollection<T> rows, IReadOnlyList<T> desired) where T : class
    {
        if (rows.SequenceEqual(desired))
            return;
        var kept = desired.ToHashSet(ReferenceEqualityComparer.Instance);
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            if (!kept.Contains(rows[index]))
                rows.RemoveAt(index);
        }

        for (var index = 0; index < desired.Count; index++)
        {
            var row = desired[index];
            if (index < rows.Count && ReferenceEquals(rows[index], row))
                continue;
            var oldIndex = rows.IndexOf(row);
            if (oldIndex >= 0)
                rows.Move(oldIndex, index);
            else
                rows.Insert(index, row);
        }
    }
}
