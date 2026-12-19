using System;
using System.Diagnostics;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using TunHotspot.Core.Models;
using TunHotspot.Core.State;

namespace TunHotspot.Desktop;

// The desktop stays unelevated. Only a single, explicitly requested ICS operation runs under UAC.
internal static class IcsElevation
{
    internal const string Switch = "--ics-operation";
    private static string UserId => WindowsIdentity.GetCurrent().User!.Value;

    public static async Task<bool> RequestAsync(Dashboard shown)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = AppContext.BaseDirectory
        };
        if (System.IO.Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.IO.Path.Combine(AppContext.BaseDirectory, "TunHotspot.Desktop.dll"));

        start.ArgumentList.Add(Switch);
        start.ArgumentList.Add(UserId);
        start.ArgumentList.Add(shown.Action.ToString());
        start.ArgumentList.Add(shown.TargetId!.Value.ToString("D"));
        start.ArgumentList.Add(shown.Status.SessionId ?? "-");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("无法请求管理员权限。");
        await child.WaitForExitAsync();
        return child.ExitCode == 0;
    }

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var service = new HotspotService(new StoragePaths());
            if (args.Length != 5 || !service.Elevated || args[1] != UserId ||
                !Enum.TryParse<PowerAction>(args[2], out var action) ||
                !Guid.TryParse(args[3], out var id))
                throw new InvalidOperationException("请使用当前 Windows 帐户授权 ICS 操作。");

            // Explicitly confirm a forced restart in this process as well if directly invoked.
            if (action == PowerAction.TakeOver && MessageBox.Show(
                "接管将断开当前设备，并可能替换已有的 ICS 共享。确认继续？", "TunHotspot · ICS",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return 2;

            await Task.Run(() => service.ExecuteAsync(action, new Preferences(id, HotspotStartMode.Ics),
                id, args[4] == "-" ? null : args[4]));
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(Errors.Describe(ex), "TunHotspot · ICS", MessageBoxButton.OK, MessageBoxImage.Warning);
            return 1;
        }
    }
}

internal static class Errors
{
    public static string Describe(Exception error)
    {
        if (error is not TunHotspotException ex) return error.Message;
        var tip = ex.ErrorCode switch
        {
            ErrorCodes.TunNotFound or ErrorCodes.TunNotUp or ErrorCodes.DefaultTunUnavailable =>
                "请先连接 VPN，或到设置中重新选择 TUN 网卡。",
            ErrorCodes.TunAmbiguous => "检测到多张网卡，请在设置中指定 TUN 网卡。",
            ErrorCodes.ProfileNotFound or ErrorCodes.TetheringNotCapable =>
                "此网卡暂不能通过 WinRT 共享。请查看诊断，或在设置中尝试 ICS 模式。",
            ErrorCodes.HotspotConflict => "已有热点或共享冲突，请先检查当前会话。",
            ErrorCodes.StateFileCorrupted => "状态文件异常，请先核对 Windows 移动热点。",
            ErrorCodes.IcsInterfaceNotVisible => "系统未向 ICS 提供热点接口，请改用 WinRT。",
            ErrorCodes.StopFailed => "未确认热点已关闭，请检查 Windows 移动热点。",
            _ => "操作未完成，请检查移动热点和 TUN 网卡。"
        };
        return $"{tip}\n\n{ex.ErrorCode}\n{ex.Message}";
    }
}
