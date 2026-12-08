namespace Floo.Core;

/// <summary>Remembers that something was shown once, as an empty file, so that it is not shown again.</summary>
public static class FirstTime
{
    /// <summary>
    /// True the first time it is called for <paramref name="what"/> in <paramref name="directory"/>,
    /// false from then on. Also false if that cannot be remembered: better unsaid than said every time.
    /// </summary>
    public static bool Take(string directory, string what)
    {
        try
        {
            using var mark = new FileStream(Path.Combine(directory, what + ".shown"), FileMode.CreateNew);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
