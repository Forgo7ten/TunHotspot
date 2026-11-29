namespace TunHotspot.Core.State;

public sealed class StoragePaths
{
    public const string StateDirEnvironmentVariable = "TUNHOTSPOT_STATE_DIR";

    public string StateDirectory { get; }
    public string SessionFilePath => Path.Combine(StateDirectory, "session.json");
    public string ConfigFilePath => Path.Combine(StateDirectory, "config.json");

    public StoragePaths(string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            StateDirectory = Path.GetFullPath(overrideDirectory);
            return;
        }

        var envOverride = Environment.GetEnvironmentVariable(StateDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            StateDirectory = Path.GetFullPath(envOverride);
            return;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        StateDirectory = Path.Combine(localAppData, "TunHotspot");
    }
}
