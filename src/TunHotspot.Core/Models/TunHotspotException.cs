namespace TunHotspot.Core.Models;

public sealed class TunHotspotException : Exception
{
    public string ErrorCode { get; }
    public string? Hint { get; }
    public ExitCode ExitCode { get; }

    public TunHotspotException(
        string errorCode,
        string message,
        ExitCode exitCode,
        string? hint = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        ExitCode = exitCode;
        Hint = hint;
    }
}
