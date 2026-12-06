using System.Runtime.InteropServices;

/// <summary>A new version's files could not be put in place. The previous files were put back.</summary>
internal sealed class SwapException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Replaces the files of an installed program with a new set, all or nothing.
///
/// The old files are moved aside rather than deleted. Windows lets a program file be moved
/// while it runs, though not deleted, so an open Floo window or a viewer session cannot stop
/// an update; it carries on from the moved copy until it is closed. If any step fails, every
/// file goes back where it was, so the installed program is never left half old, half new.
/// </summary>
internal static partial class FileSwap
{
    /// <summary>
    /// Moves every file in <paramref name="target"/> (except <paramref name="keep"/>, matched by
    /// name in the top folder) into a fresh backup folder next to it, then moves every file from
    /// <paramref name="staging"/> into <paramref name="target"/>. Returns the backup folder.
    /// </summary>
    public static string Replace(string target, string staging, string keep)
    {
        target = Path.GetFullPath(target);
        staging = Path.GetFullPath(staging);
        var backup = FreshFolder(target + ".old");

        var movedOut = new List<(string From, string To)>();
        var movedIn = new List<(string From, string To)>();
        try
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).ToList())
            {
                var relative = Path.GetRelativePath(target, file);
                if (relative.Equals(keep, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var destination = Path.Combine(backup, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
                movedOut.Add((file, destination));
            }

            foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).ToList())
            {
                var destination = Path.Combine(target, Path.GetRelativePath(staging, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
                movedIn.Add((file, destination));
            }

            return backup;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Undo in reverse: the new files back to staging, then the old ones home.
            for (var i = movedIn.Count - 1; i >= 0; i--)
            {
                TryMove(movedIn[i].To, movedIn[i].From);
            }

            for (var i = movedOut.Count - 1; i >= 0; i--)
            {
                TryMove(movedOut[i].To, movedOut[i].From);
            }

            throw new SwapException($"Could not put the new files in place ({e.Message.TrimEnd('.')}). The previous version was left as it was.", e);
        }
    }

    /// <summary>
    /// Deletes a folder the way it can be: files still in use (a window left open on the old
    /// version, say) are left for Windows to delete at the next restart, if this process may ask.
    /// Returns how it went, in a few words.
    /// </summary>
    public static string Discard(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return "nothing to remove";
        }

        try
        {
            Directory.Delete(folder, recursive: true);
            return "removed";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        var left = 0;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList())
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                left++;
                MoveFileExW(file, null, DelayUntilReboot);
            }
        }

        foreach (var directory in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length)
                     .Append(folder))
        {
            try
            {
                Directory.Delete(directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                MoveFileExW(directory, null, DelayUntilReboot);
            }
        }

        return left == 0 ? "removed" : $"{left} file(s) of the old version are still in use; they go at the next restart";
    }

    /// <summary>An empty folder at <paramref name="path"/>, or beside it if an old one cannot be cleared.</summary>
    public static string FreshFolder(string path)
    {
        if (Directory.Exists(path))
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Left over from an earlier update and still in use; use another name.
                path = $"{path}-{DateTime.UtcNow:yyyyMMddHHmmss}";
            }
        }

        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryMove(string from, string to)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(from, to, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private const uint DelayUntilReboot = 0x4;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool MoveFileExW(string existing, string? replacement, uint flags);
}
