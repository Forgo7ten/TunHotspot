using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using TunHotspot.Core.Models;
using TunHotspot.Core.State;

namespace TunHotspot.Desktop;

internal sealed class PanelModel : INotifyPropertyChanged
{
    private readonly StoragePaths _paths;
    private readonly HotspotService _service;
    private Preferences _settings = new();
    private bool _invalidSettings;
    private Task _reading = Task.CompletedTask;
    private string? _failure;
    private string? _progress;
    private CompatibilityAssessment? _assessment;
    public event PropertyChangedEventHandler? PropertyChanged;

    public PanelModel(StoragePaths paths, HotspotService service)
    {
        _paths = paths;
        _service = service;
        try { _settings = Preferences.Load(paths); }
        catch (Exception) { _invalidSettings = true; }
    }

    public Dashboard D { get; private set; } = Dashboard.Empty;
    public Preferences Settings => _settings;
    public string Stamp { get; private set; } = "正在读取…";
    public bool Busy => _progress != null;
    public bool Idle => !Busy;
    public bool CanAct => !Busy && D.Preferences == _settings && _failure == null && D.Action != PowerAction.None;
    public string Heading => _progress ?? (_failure != null ? "读取状态失败" : D.Title);
    public string Subtitle => _failure ?? (Busy ? "请稍候，正在等待系统响应" : D.Summary(DateTimeOffset.UtcNow));
    public string ActionLabel => Busy ? "请稍候" : D.ActionText;
    public bool Active => D.Managed && D.Online && _failure == null;
    public string PowerGlyph => Busy ? "\uE895" : D.Stale ? "\uE74D" : D.Foreign ? "\uEA18" : "\uE7E8";
    public Brush Indicator => BrushFor(_failure != null || D.Warning ? "Amber" : Active ? "Green" : "Muted");
    public Brush TunIndicator => BrushFor(D.Online ? "Green" : "Muted");
    public Brush RouteLeft => BrushFor(Active ? "Green" : "Line");
    public Brush RouteRight => BrushFor(D.On && D.Status.ClientCount > 0 ? "Green" : "Line");
    public string StrategyLabel => D.On || D.Stale ? "绑定方式" : "启动模式";
    public string InfoTitle => D.Foreign ? "待接管" : D.Stale ? "上次共享" : D.On ? "共享信息" : "启动配置";
    public string AdapterLabel => D.Foreign ? "候选网卡" : "TUN 网卡";
    public string DeviceLabel => D.Count + " 台";
    public string TrayText => $"TunHotspot · {Heading} · {DeviceLabel}";
    public string TraySummary => !D.On && D.Online && !D.Warning ? D.AdapterName + " 已就绪" :
        Subtitle.Split('|')[0].Trim();
    public string CheckText { get; private set; } = "只读检查，不会开关热点。";
    public string WinRt => _assessment == null ? "待检查" : _assessment.WinRtSupported ? "可用" : "不可用";
    public string Ics => _assessment?.IcsVisibility switch
    {
        HotspotIcsVisibility.IcsVisible => "接口可见",
        HotspotIcsVisibility.IcsHidden => "接口隐藏",
        HotspotIcsVisibility.UnknownWhileHotspotOff => "热点关闭，暂未知",
        HotspotIcsVisibility.ProbeUnavailable => "无法检测",
        _ => "待检查"
    };
    public bool CanCheck => !Busy && !_checking;
    private bool _checking;
    public string CheckLabel => _checking ? "检查中…" : _assessment == null ? "兼容性检查" : "重新检查";

    private static Brush BrushFor(string key) => (Brush)Application.Current.FindResource(key);
    private void Changed(string? property = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    public void Tick()
    {
        if (!D.Managed) return;
        Changed(nameof(Subtitle));
        Changed(nameof(TraySummary));
    }

    public Task RefreshAsync(bool manual = false)
    {
        if (Busy) return Task.CompletedTask;
        if (!_reading.IsCompleted) return _reading;
        return _reading = ReadAsync(manual);
    }

    private async Task ReadAsync(bool manual)
    {
        if (manual) { Stamp = "刷新中…"; Changed(nameof(Stamp)); }
        try
        {
            Dashboard next;
            do
            {
                var settings = _settings;
                var invalid = _invalidSettings;
                next = await Task.Run(() => _service.ReadAsync(settings, invalid));
            } while (next.Preferences != _settings || next.SettingsInvalid != _invalidSettings);
            if (next.TargetId != D.TargetId || next.Status.State != D.Status.State) ResetCheck();
            D = next;
            _failure = null;
            Stamp = $"更新于 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            D = Dashboard.Empty;
            ResetCheck();
            _failure = Errors.Describe(ex);
            Stamp = "刷新失败";
        }
        finally { Changed(); }
    }

    public async Task ApplyAsync(Preferences settings)
    {
        settings.Save(_paths);
        _settings = settings;
        _invalidSettings = false;
        ResetCheck();
        Changed();
        await RefreshAsync(true);
    }

    private void ResetCheck()
    {
        _assessment = null;
        CheckText = "只读检查，不会开关热点。";
    }

    public async Task CheckAsync()
    {
        if (!CanCheck) return;
        _checking = true;
        var shown = D;
        Changed();
        try
        {
            var report = await Task.Run(() => _service.DiagnoseAsync(shown.TargetId));
            if (shown.TargetId != D.TargetId || shown.Status.State != D.Status.State) return;
            _assessment = report;
            CheckText = report.UnmanagedHotspotConflict ? "热点未托管，接管将断开现有设备。" :
                !report.Tun.Detected ? "未识别到 TUN，请检查 VPN 或手动选择网卡。" :
                report.RecommendedMode switch
                {
                    RecommendedHotspotMode.WinRT => "推荐 WinRT，无需管理员权限。",
                    RecommendedHotspotMode.ICS => "推荐 ICS，操作时需要管理员授权。",
                    _ => "暂未确认可用的共享方式，请检查 TUN 和无线网卡。"
                };
        }
        catch (Exception ex) { ResetCheck(); CheckText = Errors.Describe(ex); }
        finally { _checking = false; Changed(); }
    }

    public async Task ToggleAsync()
    {
        if (!CanAct) return;
        var shown = D;
        var elevate = shown.RequiresIcs && !_service.Elevated;
        _progress = shown.Action switch
        {
            PowerAction.Stop => "正在关闭热点…",
            PowerAction.CleanUp => "正在清理会话…",
            PowerAction.TakeOver => "正在接管热点…",
            _ => "正在开启热点…"
        };
        Changed();
        try
        {
            await _reading;
            if (shown.Action != D.Action || shown.TargetId != D.TargetId || shown.Status.SessionId != D.Status.SessionId)
                throw new InvalidOperationException("热点状态已改变，请核对后重试。");
            if (shown.Foreign && !elevate && MessageBox.Show(
                $"此热点由其他程序或系统开启。接管会断开当前设备，并使用 {shown.AdapterName} 重新开启热点。" +
                "若采用 ICS，还可能替换已有共享。确认接管？", "TunHotspot · 接管热点",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            if (elevate)
                await IcsElevation.RequestAsync(shown);
            else
                await Task.Run(() => _service.ExecuteAsync(shown.Action, shown.Preferences,
                    shown.TargetId, shown.Status.SessionId));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { /* UAC cancelled. */ }
        catch (Exception ex)
        {
            MessageBox.Show(Errors.Describe(ex), "TunHotspot", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ResetCheck();
            _reading = ReadAsync(false);
            await _reading;
            _progress = null;
            Changed();
        }
    }
}
