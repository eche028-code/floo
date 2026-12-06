using System.Text;

namespace Floo.Host;

/// <summary>
/// A plain text log for the parts of the host that run with no console: the service and the
/// agent it starts. One line per event, newest last. When the file passes 1 MB it is renamed
/// to ".old" (replacing the previous one) and a fresh file is started, so the log can never
/// grow without limit.
///
/// The log holds device names, addresses and times. It never holds screen content, typed
/// keys or clipboard content.
/// </summary>
internal sealed class FileLog
{
    private const long MaxBytes = 1024 * 1024;
    private readonly string _path;
    private readonly Lock _gate = new();

    public FileLog(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    }

    public string FilePath => _path;

    public void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}";
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes)
                {
                    File.Move(_path, _path + ".old", overwrite: true);
                }

                File.AppendAllText(_path, line, Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Logging must never take the host down.
            }
        }
    }

    /// <summary>The last <paramref name="count"/> lines, oldest first.</summary>
    public IReadOnlyList<string> Tail(int count)
    {
        lock (_gate)
        {
            try
            {
                return File.Exists(_path) ? File.ReadLines(_path, Encoding.UTF8).TakeLast(count).ToArray() : [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
    }
}
