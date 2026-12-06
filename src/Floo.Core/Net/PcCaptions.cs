using System.Text.Json;
using System.Text.Json.Serialization;

namespace Floo.Core.Net;

/// <summary>
/// Short notes the person adds to PCs in the address book, such as "Mum's study", shown next to
/// each PC's name. They are kept per Windows user in the viewer's own data folder, keyed by
/// <see cref="AddressBookEntry.Key"/>, and never leave this PC: they are only a label, so a
/// damaged file is read as no captions rather than an error.
/// </summary>
public sealed class PcCaptions
{
    /// <summary>The longest caption kept, in characters.</summary>
    public const int MaxLength = 60;

    private readonly string _path;
    private readonly Lock _gate = new();
    private Dictionary<string, string> _captions = new(StringComparer.Ordinal);

    private PcCaptions(string path) => _path = path;

    public string Path => _path;

    /// <summary>Opens the captions kept in <paramref name="directory"/>, reading them if the file is there.</summary>
    public static PcCaptions Open(string directory)
    {
        var captions = new PcCaptions(System.IO.Path.Combine(System.IO.Path.GetFullPath(directory), "captions.json"));
        captions.Load();
        return captions;
    }

    /// <summary>Every caption, by entry key.</summary>
    public IReadOnlyDictionary<string, string> All
    {
        get
        {
            lock (_gate)
            {
                return new Dictionary<string, string>(_captions, StringComparer.Ordinal);
            }
        }
    }

    public string? Get(string key)
    {
        lock (_gate)
        {
            return _captions.TryGetValue(key, out var caption) ? caption : null;
        }
    }

    /// <summary>Sets the caption for <paramref name="key"/>; an empty or blank one removes it. Saves at once.</summary>
    public void Set(string key, string? caption)
    {
        var tidy = Tidy(caption);
        lock (_gate)
        {
            if (tidy is null)
            {
                if (!_captions.Remove(key))
                {
                    return;
                }
            }
            else if (_captions.TryGetValue(key, out var old) && old == tidy)
            {
                return;
            }
            else
            {
                _captions[key] = tidy;
            }

            Save();
        }
    }

    /// <summary>One line, trimmed, at most <see cref="MaxLength"/> characters; null when nothing is left.</summary>
    public static string? Tidy(string? caption)
    {
        if (caption is null)
        {
            return null;
        }

        var oneLine = string.Join(' ', caption.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (oneLine.Length > MaxLength)
        {
            oneLine = oneLine[..MaxLength].TrimEnd();
        }

        return oneLine.Length == 0 ? null : oneLine;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var file = JsonSerializer.Deserialize(File.ReadAllBytes(_path), CaptionsJsonContext.Default.CaptionsFile);
            var captions = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in file?.Captions ?? [])
            {
                if (key.Length > 0 && Tidy(value) is { } tidy)
                {
                    captions[key] = tidy;
                }
            }

            _captions = captions;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            // Only labels are lost; the address book works the same without them.
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var temp = $"{_path}.{Environment.ProcessId}.tmp";
        var file = new CaptionsFile { Captions = new Dictionary<string, string>(_captions, StringComparer.Ordinal) };
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(file, CaptionsJsonContext.Default.CaptionsFile));
        File.Move(temp, _path, overwrite: true);
    }
}

internal sealed class CaptionsFile
{
    public int Version { get; set; } = 1;

    public Dictionary<string, string>? Captions { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CaptionsFile))]
internal sealed partial class CaptionsJsonContext : JsonSerializerContext;
