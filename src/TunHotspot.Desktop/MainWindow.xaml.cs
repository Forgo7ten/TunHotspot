using System;
using System.ComponentModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TunHotspot.Core.Adapters;
using TunHotspot.Core.Models;

namespace TunHotspot.Desktop;

public partial class MainWindow : Window
{
    private readonly PanelModel _model;
    private sealed record Option(Guid? Id, string Name);
    private sealed record CommandRow(string Label, string Command);
    internal bool Exiting { get; set; }

    internal MainWindow(PanelModel model)
    {
        _model = model;
        InitializeComponent();
        DataContext = model;
        SelectNode(HotspotNode);
    }

    public void Open(string page)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        ShowPage(page);
    }

    private void ShowPage(string page)
    {
        var home = page == "Home";
        Home.Visibility = Sky.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        Details.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        CommandsPage.Visibility = page == "Commands" ? Visibility.Visible : Visibility.Collapsed;
        HealthPage.Visibility = page is "Health" or "Devices" ? Visibility.Visible : Visibility.Collapsed;
        switch (page)
        {
            case "Settings":
                PageTitle.Text = "启动设置";
                LoadOptions();
                break;
            case "Commands":
                PageTitle.Text = "命令行";
                var tun = _model.D.TargetId is Guid id ? $" --tun {id:D}" : "";
                Commands.ItemsSource = new[]
                {
                    new CommandRow("查看状态", "tunhotspot status"),
                    new CommandRow("已连接设备", "tunhotspot clients"),
                    new CommandRow("列出网卡", "tunhotspot adapters"),
                    new CommandRow("启动热点", _model.Settings.StartCommand),
                    new CommandRow("关闭热点", "tunhotspot stop"),
                    new CommandRow("检查兼容性", "tunhotspot check" + tun),
                    new CommandRow("诊断快照", "tunhotspot diagnose --json")
                };
                break;
            case "Health":
            case "Devices":
                PageTitle.Text = "连接诊断";
                SelectNode(page == "Devices" ? ClientNode : HotspotNode);
                if (page == "Health") _ = _model.CheckAsync();
                break;
        }
    }

    private void LoadOptions()
    {
        var d = _model.D;
        var selected = _model.Settings.TunId;
        var list = d.Adapters.Where(a => !a.IsHardwareInterface &&
            (TunAdapterResolver.IsTunHeuristicMatch(a) || a.Guid == selected || a.Guid == d.Status.DefaultTunGuid))
            .Select(a => new Option(a.Guid,
                $"{a.Name}　·　{(a.Status == OperationalStatus.Up ? "在线" : "离线")}　{a.IPv4Addresses.FirstOrDefault()}")).ToList();
        if (selected.HasValue && list.All(a => a.Id != selected))
            list.Add(new Option(selected, $"未找到 · {selected:D}"));
        list.Insert(0, new Option(null, d.Status.DefaultTunGuid.HasValue
            ? $"沿用 CLI 默认网卡 · {d.Status.DefaultTunDisplayName ?? d.Status.DefaultTunGuid.ToString()}"
            : "自动识别唯一在线 TUN"));
        AdapterPicker.ItemsSource = list;
        AdapterPicker.SelectedItem = list.First(a => a.Id == selected);
        ModePicker.SelectedIndex = (int)_model.Settings.Mode;
    }

    private void SelectNode(Button node)
    {
        TunNode.Tag = HotspotNode.Tag = ClientNode.Tag = null;
        node.Tag = "selected";
        AdapterInfo.Visibility = node == TunNode ? Visibility.Visible : Visibility.Collapsed;
        HotspotInfo.Visibility = node == HotspotNode ? Visibility.Visible : Visibility.Collapsed;
        ClientInfo.Visibility = node == ClientNode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NodeClick(object sender, RoutedEventArgs e) => SelectNode((Button)sender);
    private void Navigate(object sender, RoutedEventArgs e) => ShowPage((string)((Button)sender).Tag);
    private async void Refresh(object sender, RoutedEventArgs e)
    {
        await _model.RefreshAsync(true);
        if (SettingsPage.IsVisible) LoadOptions();
    }

    private async void Toggle(object sender, RoutedEventArgs e) => await _model.ToggleAsync();
    private async void Check(object sender, RoutedEventArgs e) => await _model.CheckAsync();
    private async void Apply(object sender, RoutedEventArgs e)
    {
        if (AdapterPicker.SelectedItem is not Option option || ModePicker.SelectedIndex < 0) return;
        try
        {
            await _model.ApplyAsync(new Preferences(option.Id, (HotspotStartMode)ModePicker.SelectedIndex));
            ShowPage("Home");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法保存设置"); }
    }

    private async void Copy(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        try
        {
            Clipboard.SetText((string)button.Tag);
            button.Content = "已复制";
            await System.Threading.Tasks.Task.Delay(1200);
            button.Content = "复制";
        }
        catch (ExternalException) { MessageBox.Show(this, "剪贴板正被占用，请重试。", "TunHotspot"); }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !AdapterPicker.IsDropDownOpen && !ModePicker.IsDropDownOpen) ShowPage("Home");
        if (e.Key == Key.F5) Refresh(this, e);
    }

    private void Minimize(object sender, RoutedEventArgs e) => Hide();
    private void Maximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized) Hide();
        var max = WindowState == WindowState.Maximized;
        MaximizeButton.Content = max ? "\uE923" : "\uE922";
        Frame.Margin = new Thickness(max ? SystemParameters.ResizeFrameVerticalBorderWidth +
            SystemParameters.WindowNonClientFrameThickness.Left : 0);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Exiting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }
}
