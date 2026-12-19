using System;
using System.Drawing;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TunHotspot.Core.State;
using Forms = System.Windows.Forms;
using Color = System.Windows.Media.Color;

namespace TunHotspot.Desktop;

public partial class App : Application
{
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _listener;
    private Forms.NotifyIcon? _icon;
    private Icon? _image;
    private DispatcherTimer? _timer;
    private int _elapsed;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length > 0 && e.Args[0] == IcsElevation.Switch)
        {
            Shutdown(await IcsElevation.RunAsync(e.Args));
            return;
        }

        using var user = WindowsIdentity.GetCurrent();
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\TunHotspot.Desktop." + user.User!.Value, out var first);
        if (!first)
        {
            _activate.Set();
            Shutdown();
            return;
        }

        ApplyTheme();
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        var paths = new StoragePaths();
        var model = new PanelModel(paths, new HotspotService(paths));
        var main = new MainWindow(model);
        MainWindow = main;
        var flyout = new TrayWindow(model, main);
        _listener = ThreadPool.RegisterWaitForSingleObject(_activate, (_, _) =>
            Dispatcher.BeginInvoke(new Action(() => main.Open("Home"))), null, Timeout.Infinite, false);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 TunHotspot", null, (_, _) => main.Open("Home"));
        var toggle = menu.Items.Add(model.ActionLabel, null, async (_, _) => await model.ToggleAsync());
        toggle.Enabled = false;
        menu.Items.Add("连接诊断", null, (_, _) => main.Open("Health"));
        menu.Items.Add("启动设置", null, (_, _) => main.Open("Settings"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exit = menu.Items.Add("退出程序（保留热点状态）", null, (_, _) =>
        {
            if (model.Busy) return;
            main.Exiting = true;
            Shutdown();
        });

        using (var stream = GetResourceStream(new Uri("/TunHotspot.Desktop;component/Assets/Hotspot.ico", UriKind.Relative)).Stream)
            _image = new Icon(stream, 32, 32);
        _icon = new Forms.NotifyIcon { Icon = _image, Text = "TunHotspot", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) flyout.Open();
        };
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != null) return;
            _icon.Text = model.TrayText;
            toggle.Text = model.ActionLabel;
            toggle.Enabled = model.CanAct;
            exit.Enabled = !model.Busy;
        };
        main.IsVisibleChanged += (_, _) =>
        {
            if (main.IsVisible) _ = model.RefreshAsync();
        };
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) =>
        {
            bool visible = main.IsVisible || flyout.IsVisible;
            if (visible) model.Tick();
            if (++_elapsed >= (visible ? 5 : 30))
            {
                _elapsed = 0;
                await model.RefreshAsync();
            }
        };
        _timer.Start();
        main.Show();
    }

    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs args) =>
        Dispatcher.BeginInvoke(new Action(ApplyTheme));

    private void ApplyTheme()
    {
        bool dark = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
        SetAppearance(dark);
    }

    internal void SetAppearance(bool dark)
    {
        if (!dark)
        {
            Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri("/TunHotspot.Desktop;component/Theme.xaml", UriKind.Relative) };
            return;
        }
        var theme = Resources.MergedDictionaries[0];
        static Color Hex(string hex) => (Color)System.Windows.Media.ColorConverter.ConvertFromString("#" + hex);
        void Set(string key, string rgb) => theme[key] = new SolidColorBrush(Hex(rgb));
        Set("Ink", "F2F6FF"); Set("Muted", "B5C2D4"); Set("Paper", "222933"); Set("Base", "1B212B");
        Set("Line", "384250"); Set("Stroke", "525C6A"); Set("Blue", "78BAFF"); Set("OnBlue", "061D37");
        Set("Soft", "243E5E"); Set("Green", "48DE9B"); Set("Amber", "FFC46A"); Set("Hover", "18FFFFFF");
        theme["Sky"] = new LinearGradientBrush(Hex("192436"), Hex("234E88"), 30);
        theme["Cloud"] = new LinearGradientBrush(Hex("212731"), Hex("354054"), 30);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _timer?.Stop();
        SystemEvents.UserPreferenceChanged -= PreferenceChanged;
        _listener?.Unregister(null);
        _activate?.Dispose();
        if (_icon != null)
        {
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
        }
        _image?.Dispose();
        base.OnExit(e);
    }
}
