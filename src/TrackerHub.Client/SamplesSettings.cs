using System.Globalization;

namespace TrackerHub.Client;

/// <summary>
/// Shared sample-count setting ($XDG_CONFIG_HOME/tracker-hub/samples), used by
/// both tracker-hubctl and the GUI. Default is 1500; values are clamped to
/// 50..5000.
/// </summary>
public static class SamplesSettings
{
    public const int Default = 1500;
    public const int Minimum = 50;
    public const int Maximum = 5000;

    public static string FilePath => Path.Combine(SocketPaths.DefaultConfigDir(), "samples");

    public static int Clamp(int value) => Math.Clamp(value, Minimum, Maximum);

    public static int Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path))
                return Default;
            var text = File.ReadAllText(path).Trim();
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Clamp(value) : Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Default;
        }
    }

    public static void Save(int samples)
    {
        try
        {
            var path = FilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(path, $"{Clamp(samples)}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The setting is a convenience; failing to save it is not fatal.
        }
    }
}
