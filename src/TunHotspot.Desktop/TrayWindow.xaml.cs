using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace TunHotspot.Desktop;

public partial class TrayWindow : Window
{
    private readonly PanelModel _model;
    private readonly MainWindow _main;

    internal TrayWindow(PanelModel model, MainWindow main)
    {
        _model = model;
        _main = main;
        InitializeComponent();
        DataContext = model;
        Deactivated += (_, _) => Hide();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    internal void Open()
    {
        var point = Forms.Cursor.Position;
        var area = Forms.Screen.FromPoint(point).WorkingArea;
        // Position in physical pixels. Remeasure after moving to a different DPI monitor.
        Opacity = 0;
        Show();
        var handle = new WindowInteropHelper(this).Handle;
        for (var i = 0; i < 2; i++)
        {
            var scale = VisualTreeHelper.GetDpi(this);
            var w = (int)Math.Ceiling(Width * scale.DpiScaleX);
            var h = (int)Math.Ceiling(Height * scale.DpiScaleY);
            int x = Math.Max(area.Left + 8, Math.Min(point.X - w / 2, area.Right - w - 10));
            int y = point.Y > area.Top + area.Height / 2
                ? Math.Min(point.Y, area.Bottom) - h - 10 : Math.Max(point.Y, area.Top) + 10;
            SetWindowPos(handle, IntPtr.Zero, x, Math.Max(area.Top, Math.Min(y, area.Bottom - h)), 0, 0, 0x15);
        }
        Opacity = 1;
        Activate();
        _ = _model.RefreshAsync();
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        Hide();
        _main.Open((string)((Button)sender).Tag);
    }
    private async void Refresh(object sender, RoutedEventArgs e) => await _model.RefreshAsync(true);
    private async void Toggle(object sender, RoutedEventArgs e) => await _model.ToggleAsync();
}
