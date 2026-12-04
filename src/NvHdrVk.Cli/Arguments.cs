namespace NvHdrVk.Cli;

/// <summary>Thrown for invalid command-line input; the message is shown to the user.</summary>
internal sealed class UsageException : Exception
{
    public UsageException(string message)
        : base(message)
    {
    }

    public UsageException()
    {
    }

    public UsageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// A command's arguments: positional words in order, and options as <c>--name value</c> or <c>--name=value</c>. After a
/// bare <c>--</c> everything is a positional word, so a value may begin with dashes. Every option and every positional
/// must be consumed, so a typo, or an option the command does not take, fails loudly instead of being ignored.
/// <para>
/// A command that has switches (options with no value, like <c>--detach</c>) names them when the arguments are read:
/// without that there is no telling whether the next word is the option's value.
/// </para>
/// </summary>
internal sealed class Arguments
{
    private readonly List<string> _positional = [];
    private readonly Dictionary<string, string> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _switches = new(StringComparer.Ordinal);
    private readonly HashSet<string> _consumed = new(StringComparer.Ordinal);
    private int _nextPositional;

    public Arguments(ReadOnlySpan<string> args, ReadOnlySpan<string> switches = default)
    {
        var optionsEnded = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && arg == "--")
            {
                optionsEnded = true;
                continue;
            }

            if (optionsEnded || !arg.StartsWith("--", StringComparison.Ordinal))
            {
                _positional.Add(arg);
                continue;
            }

            string name;
            string value;
            var eq = arg.IndexOf('=', StringComparison.Ordinal);
            if (switches.Contains(eq > 0 ? arg[2..eq] : arg[2..]))
            {
                name = arg[2..];
                if (eq > 0)
                {
                    throw new UsageException($"Option '--{arg[2..eq]}' takes no value.");
                }

                if (!_switches.Add(name))
                {
                    throw new UsageException($"Option '--{name}' given more than once.");
                }

                continue;
            }

            if (eq > 0)
            {
                name = arg[2..eq];
                value = arg[(eq + 1)..];
            }
            else
            {
                name = arg[2..];
                if (i + 1 >= args.Length)
                {
                    throw new UsageException($"Option '--{name}' needs a value.");
                }

                value = args[++i];
            }

            if (!_options.TryAdd(name, value))
            {
                throw new UsageException($"Option '--{name}' given more than once.");
            }
        }
    }

    /// <summary>The next positional word, or null when there are no more.</summary>
    public string? Next() => _nextPositional < _positional.Count ? _positional[_nextPositional++] : null;

    /// <summary>The next positional word; a usage error naming <paramref name="what"/> when it is missing.</summary>
    public string Required(string what) => Next() ?? throw new UsageException($"Missing {what}.");

    public string? Option(string name)
    {
        if (!_options.TryGetValue(name, out var value))
        {
            return null;
        }

        _consumed.Add(name);
        return value.Length == 0 ? throw new UsageException($"Option '--{name}' needs a value.") : value;
    }

    /// <summary>Whether the switch <paramref name="name"/> was given. Only for a name the arguments were read with.</summary>
    public bool Switch(string name)
    {
        _consumed.Add(name);
        return _switches.Contains(name);
    }

    public void EnsureAllConsumed()
    {
        if (_nextPositional < _positional.Count)
        {
            throw new UsageException($"Unexpected argument '{_positional[_nextPositional]}'.");
        }

        foreach (var name in _options.Keys.Concat(_switches))
        {
            if (!_consumed.Contains(name))
            {
                throw new UsageException($"Unknown option '--{name}'.");
            }
        }
    }
}
