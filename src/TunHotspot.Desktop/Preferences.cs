using System;
using System.IO;
using System.Text.Json;
using TunHotspot.Core.Models;
using TunHotspot.Core.State;

namespace TunHotspot.Desktop;

internal sealed record Preferences(Guid? TunId = null, HotspotStartMode Mode = HotspotStartMode.Auto)
{
    public static string Label(HotspotStartMode mode) => mode switch
    {
        HotspotStartMode.WinRt => "WinRT",
        HotspotStartMode.Ics => "ICS",
        _ => "自动"
    };

    private static string FileName(StoragePaths paths) => Path.Combine(paths.StateDirectory, "desktop.json");

    public static Preferences Load(StoragePaths paths)
    {
        var file = FileName(paths);
        if (!File.Exists(file)) return new();
        var saved = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(file));
        if (saved == null || !Enum.IsDefined(saved.Mode) || saved.TunId == Guid.Empty)
            throw new InvalidDataException("界面设置无效，请重新选择网卡和启动模式。");
        return saved;
    }

    public void Save(StoragePaths paths)
    {
        Directory.CreateDirectory(paths.StateDirectory);
        var file = FileName(paths);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public string StartCommand => "tunhotspot start"
        + (TunId is Guid id ? $" --tun {id:D}" : "")
        + (Mode == HotspotStartMode.Auto ? "" : $" --mode {Label(Mode).ToLowerInvariant()}");
}
