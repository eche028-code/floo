namespace Porthole.Core;

public static class AppInfo
{
    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}

public static class AppPaths
{
    /// <summary>
    /// Where a role ("host" or "viewer") keeps its key and paired-device list.
    /// Set PORTHOLE_DATA_DIR to move it, for example in tests.
    /// </summary>
    public static string DataDirectory(string role)
    {
        var overridden = Environment.GetEnvironmentVariable("PORTHOLE_DATA_DIR");
        var root = string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Porthole")
            : overridden;

        var directory = Path.Combine(root, role);
        Directory.CreateDirectory(directory);
        return directory;
    }
}
