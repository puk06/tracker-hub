using System.Collections.ObjectModel;
using ReactiveUI;
using TrackerHub.Client;
using TrackerHub.Gui.Services;
using TrackerHub.Gui.ViewModels.Component;

namespace TrackerHub.Gui.ViewModels.Panels;

/// <summary>Calibration groups shown in the calibration status panel.</summary>
public sealed partial class CalibrationGroupsViewModel : ViewModelBase, IDisposable
{
    private readonly Dictionary<string, CalibrationItemViewModel> _byGroup = new(StringComparer.Ordinal);
    private readonly IDisposable _subscription;

    public ObservableCollection<CalibrationItemViewModel> Items { get; } = [];

    public CalibrationGroupsViewModel(HubConnectionService hub)
    {
        _subscription = hub.Snapshots.Subscribe(ApplySnapshot);
    }

    private void ApplySnapshot(HubSnapshot snapshot)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (group, status) in snapshot.Calibrations)
        {
            seen.Add(group);
            if (_byGroup.TryGetValue(group, out var existing))
            {
                existing.Update(status);
            }
            else
            {
                var item = new CalibrationItemViewModel(status);
                _byGroup[group] = item;
                InsertSorted(item);
            }
        }

        foreach (var group in _byGroup.Keys.Where(group => !seen.Contains(group)).ToList())
        {
            var item = _byGroup[group];
            _byGroup.Remove(group);
            Items.Remove(item);
        }
    }

    private void InsertSorted(CalibrationItemViewModel item)
    {
        var position = 0;
        while (position < Items.Count && string.CompareOrdinal(Items[position].Group, item.Group) < 0)
            position++;
        Items.Insert(position, item);
    }

    public void Dispose() => _subscription.Dispose();
}
