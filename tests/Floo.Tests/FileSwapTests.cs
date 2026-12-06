using System.Diagnostics;

namespace Floo.Tests;

/// <summary>
/// The installer's file swap: new files in, old ones aside, all or nothing, even while an old
/// program is still running. Works on throwaway folders, never on Program Files.
/// </summary>
public class FileSwapTests
{
    [Fact]
    public void Replace_PutsTheNewFilesInPlace_AndKeepsTheInstallersNote()
    {
        using var root = new TempDirectory();
        var target = Folder(root, "Floo", ("floo-host.exe", "old host"), ("old-only.dll", "gone after"), ("install-state.txt", "kept"));
        var staging = Folder(root, "Floo.new", ("floo-host.exe", "new host"), ("Floo.exe", "new app"), ("sub\\data.bin", "new data"));

        var backup = FileSwap.Replace(target, staging, "install-state.txt");

        Assert.Equal("new host", File.ReadAllText(Path.Combine(target, "floo-host.exe")));
        Assert.Equal("new app", File.ReadAllText(Path.Combine(target, "Floo.exe")));
        Assert.Equal("new data", File.ReadAllText(Path.Combine(target, "sub", "data.bin")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(target, "install-state.txt")));
        Assert.False(File.Exists(Path.Combine(target, "old-only.dll")));
        Assert.Equal("old host", File.ReadAllText(Path.Combine(backup, "floo-host.exe")));
        Assert.Empty(Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories));

        Assert.Equal("removed", FileSwap.Discard(backup));
        Assert.False(Directory.Exists(backup));
    }

    [Fact]
    public void Replace_WorksWhileAProgramFromTheOldVersionIsRunning()
    {
        using var root = new TempDirectory();
        var target = Folder(root, "Floo", ("readme.txt", "old"));
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), Path.Combine(target, "floo-host.exe"));
        var staging = Folder(root, "Floo.new", ("floo-host.exe", "new host"), ("readme.txt", "new"));

        // Stands in for an open Floo window: a program running from the folder being replaced.
        using var running = Process.Start(new ProcessStartInfo(Path.Combine(target, "floo-host.exe"), "-n 30 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            var backup = FileSwap.Replace(target, staging, "install-state.txt");

            Assert.False(running.HasExited);
            Assert.Equal("new host", File.ReadAllText(Path.Combine(target, "floo-host.exe")));
            Assert.Equal("new", File.ReadAllText(Path.Combine(target, "readme.txt")));

            // Its file cannot go while it runs; that is reported, not thrown.
            Assert.Contains("still in use", FileSwap.Discard(backup));

            running.Kill();
            running.WaitForExit(5000);
            Assert.Equal("removed", FileSwap.Discard(backup));
        }
        finally
        {
            if (!running.HasExited)
            {
                running.Kill();
            }
        }
    }

    [Fact]
    public void Replace_PutsEverythingBack_WhenANewFileCannotBeMovedIn()
    {
        using var root = new TempDirectory();
        var target = Folder(root, "Floo", ("floo-host.exe", "old host"), ("Floo.exe", "old app"));
        var staging = Folder(root, "Floo.new", ("a-first.dll", "new a"), ("floo-host.exe", "new host"), ("z-last.exe", "new z"));

        // Something holds one of the new files open, so it cannot be moved.
        using (new FileStream(Path.Combine(staging, "z-last.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Assert.Throws<SwapException>(() => FileSwap.Replace(target, staging, "install-state.txt"));
            Assert.Contains("The previous version was left as it was", error.Message);
        }

        Assert.Equal(["Floo.exe", "floo-host.exe"], Names(target));
        Assert.Equal("old host", File.ReadAllText(Path.Combine(target, "floo-host.exe")));
        Assert.Equal("old app", File.ReadAllText(Path.Combine(target, "Floo.exe")));
        Assert.Equal(["a-first.dll", "floo-host.exe", "z-last.exe"], Names(staging));
    }

    [Fact]
    public void FreshFolder_UsesAnotherName_WhenAnOldOneCannotBeCleared()
    {
        using var root = new TempDirectory();
        var stale = Folder(root, "Floo.old", ("held.dll", "x"));

        using (new FileStream(Path.Combine(stale, "held.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var fresh = FileSwap.FreshFolder(stale);

            Assert.NotEqual(stale, fresh);
            Assert.True(Directory.Exists(fresh));
            Assert.Empty(Directory.EnumerateFileSystemEntries(fresh));
        }
    }

    private static string Folder(TempDirectory root, string name, params (string Path, string Text)[] files)
    {
        var folder = Path.Combine(root.Path, name);
        Directory.CreateDirectory(folder);
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        return folder;
    }

    private static string[] Names(string folder) =>
        Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;
}
