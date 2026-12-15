using Android.Content;

namespace Flora.App.Platform;

/// Configures Flora's roaming (settings, sessions, glossary, encrypted keys) and local (models,
/// temporary recordings, debug log) directories under Android's app-private internal storage.
public static class AndroidPaths
{
    public static void Init(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var filesDir = context.FilesDir?.AbsolutePath
            ?? throw new InvalidOperationException("Android FilesDir is unavailable.");
        var noBackupDir = context.NoBackupFilesDir?.AbsolutePath ?? filesDir;

        Paths.Roaming = Path.Combine(filesDir, "Flora");
        Paths.Local = Path.Combine(noBackupDir, "Flora");

        Directory.CreateDirectory(Paths.Roaming);
        Directory.CreateDirectory(Paths.Local);
        Directory.CreateDirectory(Paths.Sessions);
        Directory.CreateDirectory(Paths.Models);
        Directory.CreateDirectory(Paths.Recordings);
    }
}
