namespace Porthole.Core;

public sealed class UsageException(string message) : Exception(message);

/// <summary>Minimal argument parser shared by the two command-line tools.</summary>
public sealed class CommandLine
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _positionals = [];

    private CommandLine()
    {
    }

    public IReadOnlyList<string> Positionals => _positionals;

    /// <param name="args">Raw arguments.</param>
    /// <param name="switches">Option names that take no value, without the leading dashes.</param>
    /// <param name="valued">Option names that take a value.</param>
    public static CommandLine Parse(IReadOnlyList<string> args, string[] switches, string[] valued)
    {
        var parsed = new CommandLine();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                parsed._positionals.Add(arg);
                continue;
            }

            var name = arg[2..];
            if (switches.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                parsed._options[name] = null;
            }
            else if (valued.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                if (++i >= args.Count)
                {
                    throw new UsageException($"--{name} needs a value.");
                }

                parsed._options[name] = args[i];
            }
            else
            {
                throw new UsageException($"Unknown option --{name}.");
            }
        }

        return parsed;
    }

    public bool Has(string name) => _options.ContainsKey(name);

    public string? Value(string name) => _options.GetValueOrDefault(name);

    public int IntValue(string name, int fallback, int min, int max)
    {
        if (!_options.TryGetValue(name, out var text))
        {
            return fallback;
        }

        if (!int.TryParse(text, out var value) || value < min || value > max)
        {
            throw new UsageException($"--{name} must be a number from {min} to {max}.");
        }

        return value;
    }
}
