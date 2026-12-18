using System.Globalization;
using System.Reactive.Linq;
using ReactiveUI;
using ReactiveUI.SourceGenerators;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels.Component;

/// <summary>
/// One row in the tracker list and the source of the tracker detail panel.
/// Updated in place so the list selection stays stable across snapshots.
/// </summary>
public sealed partial class TrackerItemViewModel : ViewModelBase
{
    public ushort Index { get; }
    public string IndexText { get; }

    [Reactive] public partial string Id { get; private set; } = string.Empty;
    [Reactive] public partial string Name { get; private set; } = string.Empty;
    [Reactive] public partial string Source { get; private set; } = string.Empty;
    [Reactive] public partial string Serial { get; private set; } = string.Empty;
    [Reactive] public partial string Model { get; private set; } = string.Empty;
    [Reactive] public partial string Role { get; private set; } = "none";
    [Reactive] public partial string Group { get; private set; } = string.Empty;
    [Reactive] public partial string Capabilities { get; private set; } = string.Empty;
    [Reactive] public partial bool Connected { get; private set; }
    [Reactive] public partial bool Enabled { get; private set; }
    [Reactive] public partial byte? Battery { get; private set; }
    [Reactive] public partial bool HasPower { get; private set; }

    public string ShortId
    {
        get
        {
            var slash = Id.LastIndexOf('/');
            return slash >= 0 ? Id[(slash + 1)..] : Id;
        }
    }

    public string ConnectedText => Connected ? "connected" : "disconnected";

    public string EnabledText => Enabled ? "ON" : "OFF";

    public string BatteryText => Battery is { } battery ? string.Create(CultureInfo.InvariantCulture, $"{battery}%") : "-";

    public string RoleText => string.IsNullOrEmpty(Role) ? "none" : Role;

    public TrackerItemViewModel(TrackerInfo info)
    {
        Index = info.Index;
        IndexText = info.Index.ToString(CultureInfo.InvariantCulture);

        // Derived display properties follow their reactive fields.
        this.WhenAnyValue(x => x.Id).Subscribe(_ => this.RaisePropertyChanged(nameof(ShortId)));
        this.WhenAnyValue(x => x.Connected).Subscribe(_ => this.RaisePropertyChanged(nameof(ConnectedText)));
        this.WhenAnyValue(x => x.Enabled).Subscribe(_ => this.RaisePropertyChanged(nameof(EnabledText)));
        this.WhenAnyValue(x => x.Battery).Subscribe(_ => this.RaisePropertyChanged(nameof(BatteryText)));
        this.WhenAnyValue(x => x.Role).Subscribe(_ => this.RaisePropertyChanged(nameof(RoleText)));

        Update(info);
    }

    public void Update(TrackerInfo info)
    {
        Id = info.Id;
        Name = info.Name;
        Source = info.Source;
        Serial = info.Serial;
        Model = info.Model;
        Role = info.Role;
        Group = info.Group;
        Capabilities = info.Capabilities.Count == 0 ? string.Empty : string.Join(", ", info.Capabilities);
        Connected = info.Connected;
        Enabled = info.Enabled;
        Battery = info.Battery;
        HasPower = info.Capabilities.Contains("power");
    }
}
