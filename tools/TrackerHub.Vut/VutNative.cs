using System.Runtime.InteropServices;

namespace TrackerHub.Vut;

/// <summary>Managed copy of the SDK tracker data handed to callbacks.</summary>
public readonly record struct VutTrackerData(
    uint Id,
    uint Flags,
    byte State,
    long TimestampUs,
    float LocX, float LocY, float LocZ,
    float RotX, float RotY, float RotZ, float RotW,
    float VelX, float VelY, float VelZ,
    float AngVelX, float AngVelY, float AngVelZ,
    byte Battery);

/// <summary>Callbacks invoked from the SDK tracker thread.</summary>
public sealed class VutCallbacks
{
    public Action? ServerStart { get; init; }
    public Action? ServerStop { get; init; }
    public Action<uint, string>? Add { get; init; }
    public Action<VutTrackerData>? Update { get; init; }
    public Action<uint, int, int>? Click { get; init; }
    public Action<uint>? Remove { get; init; }
    public Action<string, string, byte[], uint>? CommandResponse { get; init; }
}

/// <summary>
/// P/Invoke bindings for libvutshim.so, the C ABI shim around HTC's C++
/// VIVE Ultimate Tracker SDK. The shim and libultimate-tracker.so live next
/// to the executable.
/// </summary>
public static unsafe class VutNative
{
    private const string Library = "vutshim";

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    internal struct NativeTrackerData
    {
        [FieldOffset(0)] public float LocX;
        [FieldOffset(4)] public float LocY;
        [FieldOffset(8)] public float LocZ;
        [FieldOffset(12)] public float RotX;
        [FieldOffset(16)] public float RotY;
        [FieldOffset(20)] public float RotZ;
        [FieldOffset(24)] public float RotW;
        [FieldOffset(28)] public float VelX;
        [FieldOffset(32)] public float VelY;
        [FieldOffset(36)] public float VelZ;
        [FieldOffset(40)] public float AngVelX;
        [FieldOffset(44)] public float AngVelY;
        [FieldOffset(48)] public float AngVelZ;
        [FieldOffset(56)] public long TimestampUs;
        [FieldOffset(64)] public uint Id;
        [FieldOffset(68)] public uint Flags;
        [FieldOffset(72)] public byte State;
        [FieldOffset(73)] public byte Button;
        [FieldOffset(74)] public byte Clicks;
        [FieldOffset(75)] public byte Battery;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCallbacks
    {
        public IntPtr User;
        public IntPtr ServerStart;
        public IntPtr ServerStop;
        public IntPtr Add;
        public IntPtr Update;
        public IntPtr Click;
        public IntPtr Remove;
        public IntPtr CommandResponse;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ServerStartDelegate(IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ServerStopDelegate(IntPtr user);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void AddDelegate(IntPtr user, uint trackerId, IntPtr name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UpdateDelegate(IntPtr user, NativeTrackerData* data);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ClickDelegate(IntPtr user, uint trackerId, int buttonId, int clicks);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void RemoveDelegate(IntPtr user, uint trackerId);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CommandResponseDelegate(IntPtr user, IntPtr command, IntPtr result, IntPtr trackerStates, uint numTrackers);

    [DllImport(Library, EntryPoint = "th_start", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeStart(ref NativeCallbacks callbacks);

    [DllImport(Library, EntryPoint = "th_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeStop();

    [DllImport(Library, EntryPoint = "th_send_command", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeSendCommand([MarshalAs(UnmanagedType.LPUTF8Str)] string command);

    [DllImport(Library, EntryPoint = "th_get_timestamp", CallingConvention = CallingConvention.Cdecl)]
    private static extern long NativeGetTimestamp();

    [DllImport(Library, EntryPoint = "th_get_num_trackers", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint NativeGetNumTrackers();

    [DllImport(Library, EntryPoint = "th_get_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr NativeGetVersion();

    // Keep the delegates alive for as long as the native subscriber exists.
    private static ServerStartDelegate? _serverStart;
    private static ServerStopDelegate? _serverStop;
    private static AddDelegate? _add;
    private static UpdateDelegate? _update;
    private static ClickDelegate? _click;
    private static RemoveDelegate? _remove;
    private static CommandResponseDelegate? _commandResponse;
    private static VutCallbacks? _callbacks;

    static VutNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(VutNative).Assembly, (name, _, _) =>
        {
            if (name != Library)
                return IntPtr.Zero;
            var path = Path.Combine(AppContext.BaseDirectory, "libvutshim.so");
            return NativeLibrary.Load(path);
        });
    }

    /// <summary>Starts the SDK tracker server. Returns true on success.</summary>
    public static bool Start(VutCallbacks callbacks)
    {
        _callbacks = callbacks;
        _serverStart = _ => Invoke(callbacks.ServerStart);
        _serverStop = _ => Invoke(callbacks.ServerStop);
        _add = (_, trackerId, name) =>
        {
            var callback = _callbacks?.Add;
            if (callback is null)
                return;
            try
            {
                callback(trackerId, Marshal.PtrToStringUTF8(name) ?? "");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"vut callback add failed: {ex.Message}");
            }
        };
        _update = (_, data) =>
        {
            var callback = _callbacks?.Update;
            if (callback is null || data == null)
                return;
            try
            {
                callback(new VutTrackerData(
                    data->Id, data->Flags, data->State, data->TimestampUs,
                    data->LocX, data->LocY, data->LocZ,
                    data->RotX, data->RotY, data->RotZ, data->RotW,
                    data->VelX, data->VelY, data->VelZ,
                    data->AngVelX, data->AngVelY, data->AngVelZ,
                    data->Battery));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"vut callback update failed: {ex.Message}");
            }
        };
        _click = (_, trackerId, buttonId, clicks) => Invoke(() => _callbacks?.Click?.Invoke(trackerId, buttonId, clicks));
        _remove = (_, trackerId) => Invoke(() => _callbacks?.Remove?.Invoke(trackerId));
        _commandResponse = (_, command, result, trackerStates, numTrackers) =>
        {
            var callback = _callbacks?.CommandResponse;
            if (callback is null)
                return;
            try
            {
                var states = new byte[numTrackers];
                if (trackerStates != IntPtr.Zero && numTrackers > 0)
                    Marshal.Copy(trackerStates, states, 0, (int)numTrackers);
                callback(Marshal.PtrToStringUTF8(command) ?? "", Marshal.PtrToStringUTF8(result) ?? "", states, numTrackers);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"vut callback command_response failed: {ex.Message}");
            }
        };

        var native = new NativeCallbacks
        {
            User = IntPtr.Zero,
            ServerStart = Marshal.GetFunctionPointerForDelegate(_serverStart),
            ServerStop = Marshal.GetFunctionPointerForDelegate(_serverStop),
            Add = Marshal.GetFunctionPointerForDelegate(_add),
            Update = Marshal.GetFunctionPointerForDelegate(_update),
            Click = Marshal.GetFunctionPointerForDelegate(_click),
            Remove = Marshal.GetFunctionPointerForDelegate(_remove),
            CommandResponse = Marshal.GetFunctionPointerForDelegate(_commandResponse),
        };

        return NativeStart(ref native) == 0;
    }

    public static void Stop()
    {
        NativeStop();
        _callbacks = null;
    }

    public static bool SendCommand(string command) => NativeSendCommand(command) != 0;

    public static long GetTimestamp() => NativeGetTimestamp();

    public static uint GetNumTrackers() => NativeGetNumTrackers();

    public static string GetVersion() => Marshal.PtrToStringUTF8(NativeGetVersion()) ?? "unknown";

    private static void Invoke(Action? action)
    {
        if (action is null)
            return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"vut callback failed: {ex.Message}");
        }
    }
}
