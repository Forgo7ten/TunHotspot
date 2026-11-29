using TunHotspot.Core.Models;

namespace TunHotspot.Cli.Parsing;

public sealed class CliArguments
{
    private static readonly HashSet<string> BooleanFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "--json",
        "-h",
        "--help",
        "/?",
        "--version",
        "--save-default",
        "--force",
        "--all",
        "--probe-hotspot"
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--tun",
        "--mode"
    };

    private readonly HashSet<string> _presentFlags;
    private readonly Dictionary<string, string> _optionValues;

    public string? CommandName { get; }
    public IReadOnlyList<string> PositionalArgs { get; }
    public bool Json => _presentFlags.Contains("--json");
    public bool Help => _presentFlags.Contains("--help");
    public bool Version => _presentFlags.Contains("--version");

    private CliArguments(
        string? commandName,
        IReadOnlyList<string> positionalArgs,
        HashSet<string> presentFlags,
        Dictionary<string, string> optionValues)
    {
        CommandName = commandName;
        PositionalArgs = positionalArgs;
        _presentFlags = presentFlags;
        _optionValues = optionValues;
    }

    public static bool ContainsJsonFlag(IReadOnlyList<string>? rawArgs)
    {
        if (rawArgs is null)
        {
            return false;
        }

        foreach (var arg in rawArgs)
        {
            if (string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string? PeekCommandName(IReadOnlyList<string>? rawArgs)
    {
        if (rawArgs is null)
        {
            return null;
        }

        for (int i = 0; i < rawArgs.Count; i++)
        {
            var token = rawArgs[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (ValueOptions.Contains(token))
            {
                if (i + 1 < rawArgs.Count && !rawArgs[i + 1].StartsWith('-'))
                {
                    i++;
                }
                continue;
            }

            if (token.StartsWith('-') || token == "/?")
            {
                continue;
            }

            return token.Trim().ToLowerInvariant();
        }

        return null;
    }

    public static CliArguments Parse(IReadOnlyList<string> rawArgs)
    {
        if (rawArgs is null)
        {
            throw new ArgumentNullException(nameof(rawArgs));
        }

        var presentFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var optionValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positionals = new List<string>();
        string? commandName = null;

        for (int i = 0; i < rawArgs.Count; i++)
        {
            var token = rawArgs[i];
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            if (token is "-h" or "/?" || string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase))
            {
                presentFlags.Add("--help");
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal) && token.Contains('='))
            {
                var eqIndex = token.IndexOf('=');
                var optName = token[..eqIndex];
                var optVal = token[(eqIndex + 1)..];

                if (ValueOptions.Contains(optName))
                {
                    if (string.IsNullOrWhiteSpace(optVal))
                    {
                        throw new TunHotspotException(
                            ErrorCodes.InvalidArguments,
                            $"Option '{optName}' requires a non-empty value.",
                            ExitCode.GeneralError,
                            GetValueOptionHint(optName));
                    }

                    optionValues[optName.ToLowerInvariant()] = optVal;
                    continue;
                }

                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Unknown or invalid option '{optName}'.",
                    ExitCode.GeneralError,
                    "Run 'tunhotspot --help' for usage information.");
            }

            if (BooleanFlags.Contains(token))
            {
                presentFlags.Add(token.ToLowerInvariant());
                continue;
            }

            if (ValueOptions.Contains(token))
            {
                if (i + 1 >= rawArgs.Count || string.IsNullOrWhiteSpace(rawArgs[i + 1]))
                {
                    throw new TunHotspotException(
                        ErrorCodes.InvalidArguments,
                        $"Option '{token}' requires a value.",
                        ExitCode.GeneralError,
                        GetValueOptionHint(token));
                }

                var next = rawArgs[++i];
                if (next.StartsWith('-'))
                {
                    throw new TunHotspotException(
                        ErrorCodes.InvalidArguments,
                        $"Option '{token}' requires a value, but got option '{next}'.",
                        ExitCode.GeneralError,
                        GetValueOptionHint(token));
                }

                optionValues[token.ToLowerInvariant()] = next;
                continue;
            }

            if (token.StartsWith('-'))
            {
                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Unknown option '{token}'.",
                    ExitCode.GeneralError,
                    "Run 'tunhotspot --help' to view supported options.");
            }

            if (commandName is null)
            {
                commandName = token.Trim().ToLowerInvariant();
            }
            else
            {
                positionals.Add(token);
            }
        }

        return new CliArguments(commandName, positionals, presentFlags, optionValues);
    }

    public bool HasFlag(string flagName) => _presentFlags.Contains(flagName);

    public string? GetOptionValue(string optionName) =>
        _optionValues.TryGetValue(optionName, out var val) ? val : null;

    public void EnsureAllowedOptions(
        string commandName,
        IReadOnlyCollection<string>? allowedFlags = null,
        IReadOnlyCollection<string>? allowedValueOptions = null,
        int maxPositionalArgs = 0)
    {
        foreach (var flag in _presentFlags)
        {
            if (string.Equals(flag, "--json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(flag, "--help", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (allowedFlags is null || !allowedFlags.Contains(flag, StringComparer.OrdinalIgnoreCase))
            {
                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Option '{flag}' is not supported by the '{commandName}' command.",
                    ExitCode.GeneralError,
                    $"Run 'tunhotspot {commandName} --help' to see valid options.");
            }
        }

        foreach (var opt in _optionValues.Keys)
        {
            if (allowedValueOptions is null || !allowedValueOptions.Contains(opt, StringComparer.OrdinalIgnoreCase))
            {
                throw new TunHotspotException(
                    ErrorCodes.InvalidArguments,
                    $"Option '{opt}' is not supported by the '{commandName}' command.",
                    ExitCode.GeneralError,
                    $"Run 'tunhotspot {commandName} --help' to see valid options.");
            }
        }

        if (PositionalArgs.Count > maxPositionalArgs)
        {
            throw new TunHotspotException(
                ErrorCodes.InvalidArguments,
                $"Unexpected argument '{PositionalArgs[maxPositionalArgs]}' for '{commandName}'.",
                ExitCode.GeneralError,
                $"Run 'tunhotspot {commandName} --help' to see valid arguments.");
            }
    }

    private static string GetValueOptionHint(string optionName) =>
        string.Equals(optionName, "--mode", StringComparison.OrdinalIgnoreCase)
            ? "Supported modes: 'auto', 'winrt', or 'ics'."
            : "Provide an adapter Name, Description, or GUID after '--tun'.";
}
