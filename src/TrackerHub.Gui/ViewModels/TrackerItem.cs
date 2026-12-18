using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TrackerHub.Protocol;

namespace TrackerHub.Gui.ViewModels;

/// <summary>One row in the tracker list. Updated in place to keep the selection stable.</summary>
public sealed class TrackerItem : ObservableObject
{
    public ushort IndexValue { get; }
    public string IndexText { get; }

    private string _id = "";
    private string _name = "";
    private string _source = "";
    private string _serial = "";
    private string _model = "";
    private string _role = "none";
    private string _group = "";
    private string _capabilities = "";
    private bool _connected;
    private bool _enabled;
    private bool _hasPower;
    private byte? _battery;

    public TrackerItem(TrackerInfo info)
    {
        IndexValue = info.Index;
        IndexText = info.Index.ToString(CultureInfo.InvariantCulture);
        Update(info);
    }

    public string Id
    {
        get => _id;
        private set
        {
            if (SetProperty(ref _id, value))
                OnPropertyChanged(nameof(ShortId));
        }
    }

    public string ShortId
    {
        get
        {
            var slash = _id.LastIndexOf('/');
            return slash >= 0 ? _id[(slash + 1)..] : _id;
        }
    }

    public string Name { get => _name; private set => SetProperty(ref _name, value); }

    public string Source { get => _source; private set => SetProperty(ref _source, value); }

    public string Serial
    {
        get => _serial;
        private set
        {
            if (SetProperty(ref _serial, value))
                OnPropertyChanged(nameof(HasSerial));
        }
    }

    public bool HasSerial => !string.IsNullOrEmpty(_serial);

    public string Model
    {
        get => _model;
        private set
        {
            if (SetProperty(ref _model, value))
                OnPropertyChanged(nameof(HasModel));
        }
    }

    public bool HasModel => !string.IsNullOrEmpty(_model);

    public string Role
    {
        get => _role;
        private set
        {
            if (SetProperty(ref _role, value))
                OnPropertyChanged(nameof(RoleText));
        }
    }

    public string RoleText => string.IsNullOrEmpty(_role) ? "none" : _role;

    public string Group { get => _group; private set => SetProperty(ref _group, value); }

    public string Capabilities
    {
        get => _capabilities;
        private set
        {
            if (SetProperty(ref _capabilities, value))
                OnPropertyChanged(nameof(HasCapabilities));
        }
    }

    public bool HasCapabilities => !string.IsNullOrEmpty(_capabilities);

    public bool Connected
    {
        get => _connected;
        private set
        {
            if (SetProperty(ref _connected, value))
                OnPropertyChanged(nameof(ConnectedText));
        }
    }

    public string ConnectedText => _connected ? "connected" : "disconnected";

    public bool Enabled
    {
        get => _enabled;
        private set
        {
            if (SetProperty(ref _enabled, value))
                OnPropertyChanged(nameof(EnabledText));
        }
    }

    public string EnabledText => _enabled ? "ON" : "OFF";

    public byte? Battery
    {
        get => _battery;
        private set
        {
            if (SetProperty(ref _battery, value))
                OnPropertyChanged(nameof(BatteryText));
        }
    }

    public string BatteryText => _battery is { } battery ? $"{battery}%" : "-";

    public bool HasPower { get => _hasPower; private set => SetProperty(ref _hasPower, value); }

    public void Update(TrackerInfo info)
    {
        Id = info.Id;
        Name = info.Name;
        Source = info.Source;
        Serial = info.Serial;
        Model = info.Model;
        Role = info.Role;
        Group = info.Group;
        Capabilities = info.Capabilities.Count == 0 ? "" : string.Join(", ", info.Capabilities);
        Connected = info.Connected;
        Enabled = info.Enabled;
        Battery = info.Battery;
        HasPower = info.Capabilities.Contains("power");
    }
}
