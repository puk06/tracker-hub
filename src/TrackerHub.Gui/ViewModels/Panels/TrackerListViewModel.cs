using System.Collections.ObjectModel;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Client;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Component;

namespace TrackerHub.Gui.ViewModels.Panels;

/// <summary>Tracker list and current selection. Items are updated in place.</summary>
public sealed partial class TrackerListViewModel : ViewModelBase, IDisposable
{
    private readonly Dictionary<ushort, TrackerItemViewModel> _byIndex = new();
    private readonly IDisposable _subscription;

    public ObservableCollection<TrackerItemViewModel> Items { get; } = [];

    [Reactive] public partial TrackerItemViewModel? SelectedTracker { get; set; }

    public TrackerListViewModel(HubConnectionService hub)
    {
        _subscription = hub.Snapshots.Subscribe(ApplySnapshot);
    }

    private void ApplySnapshot(HubSnapshot snapshot)
    {
        var seen = new HashSet<ushort>();
        foreach (var info in snapshot.Trackers)
        {
            seen.Add(info.Index);
            if (_byIndex.TryGetValue(info.Index, out var existing))
            {
                existing.Update(info);
            }
            else
            {
                var item = new TrackerItemViewModel(info);
                _byIndex[info.Index] = item;
                InsertSorted(item);
            }
        }

        foreach (var index in _byIndex.Keys.Where(index => !seen.Contains(index)).ToList())
        {
            var item = _byIndex[index];
            _byIndex.Remove(index);
            Items.Remove(item);
            if (ReferenceEquals(SelectedTracker, item))
                SelectedTracker = null;
        }

        if (SelectedTracker is null && Items.Count > 0)
            SelectedTracker = Items[0];
    }

    private void InsertSorted(TrackerItemViewModel item)
    {
        var position = 0;
        while (position < Items.Count && Items[position].Index < item.Index)
            position++;
        Items.Insert(position, item);
    }

    public void SelectRelative(int offset)
    {
        if (Items.Count == 0)
            return;

        var index = SelectedTracker is null ? 0 : Items.IndexOf(SelectedTracker) + offset;
        SelectedTracker = Items[Math.Clamp(index, 0, Items.Count - 1)];
    }

    public void Dispose() => _subscription.Dispose();
}
