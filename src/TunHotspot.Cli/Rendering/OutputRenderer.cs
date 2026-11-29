using System.Text.Json;
using System.Text.Json.Serialization;

namespace TunHotspot.Cli.Rendering;

public sealed class OutputRenderer : IOutputRenderer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    public OutputRenderer(TextWriter? stdout = null, TextWriter? stderr = null)
    {
        _stdout = stdout ?? Console.Out;
        _stderr = stderr ?? Console.Error;
    }

    public void WriteSuccess<T>(string commandName, T data, bool jsonMode, Action<TextWriter, T> humanFormatter)
    {
        if (jsonMode)
        {
            var envelope = new JsonSuccessEnvelope<T>(
                Ok: true,
                Command: commandName,
                Data: data);
            _stdout.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
            return;
        }

        humanFormatter(_stdout, data);
    }

    public void WriteError(string commandName, string errorCode, string message, string? hint, bool jsonMode)
    {
        if (jsonMode)
        {
            var envelope = new JsonErrorEnvelope(
                Ok: false,
                Command: commandName,
                Error: new JsonErrorDetail(errorCode, message, hint));
            _stdout.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
            return;
        }

        _stderr.WriteLine($"Error [{errorCode}]: {message}");
        if (!string.IsNullOrWhiteSpace(hint))
        {
            _stderr.WriteLine($"Hint: {hint}");
        }
    }

    private sealed record JsonSuccessEnvelope<T>(
        bool Ok,
        string Command,
        T Data);

    private sealed record JsonErrorDetail(
        string Code,
        string Message,
        string? Hint);

    private sealed record JsonErrorEnvelope(
        bool Ok,
        string Command,
        JsonErrorDetail Error);
}
