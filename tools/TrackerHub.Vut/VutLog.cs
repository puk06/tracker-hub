namespace TrackerHub.Vut;

internal static class VutLog
{
    private static readonly object Sync = new();

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        lock (Sync)
            Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {level,-5} vut: {message}");
    }
}
