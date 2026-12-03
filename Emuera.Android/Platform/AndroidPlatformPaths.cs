using Android.Content;
using MinorShift.Emuera.Platform;

namespace Emuera.Android.Platform;

/// <summary>
/// Android implementation of IPlatformPaths.
/// Stores saves and configuration independently of the installed content revision.
/// </summary>
public class AndroidPlatformPaths(Context context, string gameRootDirectory) : IPlatformPaths
{
    public string GameRootDirectory { get; } = gameRootDirectory;

    public string SaveDirectory { get; } =
        Path.Combine(context.FilesDir!.AbsolutePath, "sav");

    public string ConfigFilePath { get; } =
        Path.Combine(context.FilesDir!.AbsolutePath, "emuera.config");

    /// <summary>
    /// Redirect engine log files to internal app storage so they can always be written,
    /// even when the game root is on scoped external storage (which is read-only for logs).
    /// </summary>
    public string LogDirectory { get; } =
        Path.Combine(context.FilesDir!.AbsolutePath, "logs");
}
