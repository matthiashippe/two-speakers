using System.IO;

namespace TwoSpeakers;

/// <summary>Appends to %LOCALAPPDATA%\TwoSpeakers\log.txt, because the first tests run on someone else's PC.</summary>
static class Log
{
    public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwoSpeakers");
    public static readonly string FilePath = Path.Combine(Folder, "log.txt");
    private static readonly Lock Gate = new();

    static Log()
    {
        Directory.CreateDirectory(Folder);
        if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 2_000_000)
            File.Move(FilePath, Path.Combine(Folder, "log.old.txt"), overwrite: true);
    }

    public static void Write(string message)
    {
        lock (Gate) File.AppendAllText(FilePath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
    }

    public static void Error(string context, Exception e) => Write($"{context}: {e}");
}
