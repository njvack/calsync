using System.Globalization;

namespace Calsync.Core;

/// <summary>Writes calsync.py-style lines (<c>2026-12-02T23:19:41 create in ...</c>) to a file.</summary>
public sealed class FileLog(string path)
{
    private readonly Lock _lock = new();

    public string Path { get; } = path;

    public void Write(string message)
    {
        // Local time without a zone, like Python's datetime.now().isoformat(timespec='seconds').
        var line = $"{DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)} {message}{Environment.NewLine}";
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.AppendAllText(Path, line);
            }
            catch (IOException) { /* A log write never stops a sync. */ }
            catch (UnauthorizedAccessException) { }
        }
    }
}
