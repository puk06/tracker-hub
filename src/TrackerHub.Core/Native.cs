using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TrackerHub.Core;

/// <summary>Linux-specific helpers: peer credentials, monotonic clock, signals.</summary>
internal static partial class Native
{
    public const int SigTerm = 15;
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;
    private const int ClockMonotonic = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Ucred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc", EntryPoint = "getuid")]
    private static extern uint NativeGetUid();

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int NativeGetSockOpt(int socket, int level, int optionName, ref Ucred value, ref uint length);

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int NativeKill(int pid, int signal);

    [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
    private static extern int NativeClockGetTime(int clockId, out Timespec time);

    public static uint GetUid() => NativeGetUid();

    /// <summary>Throws when the connected peer belongs to a different user.</summary>
    public static void CheckPeerUid(Socket socket)
    {
        var credential = new Ucred();
        uint length = (uint)Marshal.SizeOf<Ucred>();
        var result = NativeGetSockOpt(socket.Handle.ToInt32(), SolSocket, SoPeerCred, ref credential, ref length);
        if (result != 0)
            throw new InvalidOperationException($"reading peer credentials failed: errno {Marshal.GetLastWin32Error()}");

        var uid = NativeGetUid();
        if (credential.Uid != uid)
            throw new UnauthorizedAccessException($"peer uid {credential.Uid} does not match server uid {uid}");
    }

    public static bool TryKill(int pid, int signal) => NativeKill(pid, signal) == 0;

    /// <summary>CLOCK_MONOTONIC in nanoseconds, the clock used by protocol timestamps.</summary>
    public static long MonotonicNs()
    {
        if (NativeClockGetTime(ClockMonotonic, out var time) != 0)
            throw new InvalidOperationException($"clock_gettime failed: errno {Marshal.GetLastWin32Error()}");
        return time.Seconds * 1_000_000_000L + time.Nanoseconds;
    }
}
