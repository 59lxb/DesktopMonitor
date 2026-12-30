using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace DesktopMonitor;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var instance = new Mutex(true, @"Local\DesktopMonitor", out bool first);
        if (!first) return;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        using var window = new MonitorWindow();
        Application.Run(window);
        GC.KeepAlive(instance);
    }
}

sealed class MonitorWindow : Form
{
    enum WindowLayer { Top, Normal, Bottom }

    const string SettingsKey = @"HKEY_CURRENT_USER\Software\DesktopMonitor";
    const string LayerValue = "WindowLayer";
    WindowLayer layer = WindowLayer.Top;
    readonly ToolStripMenuItem top = new("顶层");
    readonly ToolStripMenuItem normal = new("正常");
    readonly ToolStripMenuItem bottom = new("底层");
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string StartupName = "DesktopMonitor";
    readonly string command = $"\"{Application.ExecutablePath}\"";
    readonly ContextMenuStrip menu = new();
    readonly ToolStripMenuItem startup = new("开机启动");
    readonly ToolTip memoryTip = new() { ShowAlways = true };
    readonly NotifyIcon tray;
    readonly CancellationTokenSource stop = new();
    Task? sampling;
    readonly Font font = new("Microsoft YaHei UI", 12, GraphicsUnit.Pixel);
    Reading reading = new();
    Point? dragOffset;
    bool dragging;
    string? cleanupStatus;
    const int MemoryLeft = 40;
    const int MemoryWidth = 40;

    public MonitorWindow()
    {
        Text = "桌面监控";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        ResizeForDpi();
        var area = Screen.PrimaryScreen!.WorkingArea;
        Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);

        menu.Items.Add("显示 / 隐藏", null, (_, _) => ToggleVisibility());
        var layers = new ToolStripMenuItem("窗口层级");
        layers.DropDownItems.AddRange([top, normal, bottom]);
        top.Click += (_, _) => SetLayer(WindowLayer.Top);
        normal.Click += (_, _) => SetLayer(WindowLayer.Normal);
        bottom.Click += (_, _) => SetLayer(WindowLayer.Bottom);
        menu.Items.Add(layers);
        LoadLayer();
        menu.Items.Add(startup);
        menu.Items.Add("退出", null, (_, _) => Close());
        menu.Opening += (_, _) => UpdateStartup(false);
        startup.Click += (_, _) => UpdateStartup(true);
        ContextMenuStrip = menu;
        tray = new NotifyIcon { Text = Text, Icon = SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => ToggleVisibility();
    }

    void LoadLayer()
    {
        try
        {
            layer = Registry.GetValue(SettingsKey, LayerValue, null) switch
            {
                nameof(WindowLayer.Normal) => WindowLayer.Normal,
                nameof(WindowLayer.Bottom) => WindowLayer.Bottom,
                _ => WindowLayer.Top
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            System.Diagnostics.Trace.WriteLine(ex);
        }
        ApplyLayer();
    }

    void SetLayer(WindowLayer value)
    {
        layer = value;
        ApplyLayer();
        try
        {
            Registry.SetValue(SettingsKey, LayerValue, layer.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show($"无法保存窗口层级：{ex.Message}", "窗口层级");
        }
    }

    void ApplyLayer()
    {
        top.Checked = layer == WindowLayer.Top;
        normal.Checked = layer == WindowLayer.Normal;
        bottom.Checked = layer == WindowLayer.Bottom;
        TopMost = top.Checked;
        if (Visible && !TopMost) PositionWindow();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && layer == WindowLayer.Bottom) PositionWindow();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        // Windows 激活窗口时会将其前移，底层模式下需重新置底。
        if (layer == WindowLayer.Bottom) PositionWindow();
    }

    void PositionWindow()
    {
        // HWND_TOP 将窗口移到普通窗口前方，HWND_BOTTOM 将窗口移到最底部。
        const int hwndTop = 0, hwndBottom = 1;
        const uint noSize = 0x0001, noMove = 0x0002, noActivate = 0x0010;
        SetWindowPos(Handle, layer == WindowLayer.Bottom ? hwndBottom : hwndTop,
            0, 0, 0, 0, noSize | noMove | noActivate);
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    void ToggleVisibility()
    {
        if (Visible) Hide();
        else Show();
    }

    void UpdateStartup(bool toggle)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, toggle);
            startup.Checked = ChangeStartup(key, toggle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show(ex.Message, "开机启动");
        }
    }

    bool ChangeStartup(RegistryKey? key, bool toggle)
    {
        bool enabled = key?.GetValue(StartupName) as string == command;
        if (!toggle) return enabled;
        if (key == null) throw new IOException("无法打开当前用户的启动项");
        if (enabled) key.DeleteValue(StartupName, false);
        else key.SetValue(StartupName, command, RegistryValueKind.String);
        return !enabled;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        var token = stop.Token;
        // 驱动初始化及采样在后台进行，避免阻塞拖动和托盘菜单。
        var progress = new Progress<Reading>(value =>
        {
            reading = value;
            Invalidate();
        });
        sampling = Task.Run(() => Sensors.Run(progress, token));
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        stop.Cancel();
        // 正常退出时给采集线程留出关闭传感器的时间，驱动卡住时也能退出。
        if (sampling?.Wait(1500) != false) stop.Dispose();
        tray.Dispose();
        memoryTip.Dispose();
        menu.Dispose();
        font.Dispose();
        base.OnFormClosed(e);
    }

    void ResizeForDpi() => ClientSize = new Size(LogicalToDeviceUnits(250), LogicalToDeviceUnits(39));

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ResizeForDpi();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        SetMemoryHover(false);
        if (e.Button != MouseButtons.Left) return;
        dragOffset = e.Location;
        dragging = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetMemoryHover(e.Button == MouseButtons.None && InMemoryBlock(e.Location));
        if (dragOffset is not Point offset || e.Button != MouseButtons.Left) return;
        // 按系统拖动阈值区分单击与拖动，避免轻微手抖移动窗口。
        var size = SystemInformation.DragSize;
        var threshold = new Rectangle(offset.X - size.Width / 2, offset.Y - size.Height / 2, size.Width, size.Height);
        if (!dragging && threshold.Contains(e.Location)) return;
        dragging = true;
        Location = new Point(MousePosition.X - offset.X, MousePosition.Y - offset.Y);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetMemoryHover(false);
    }

    void SetMemoryHover(bool hovering)
    {
        // 仅在跨越内存区边界时更新，避免鼠标移动时反复弹出提示。
        var cursor = hovering ? Cursors.Hand : Cursors.Default;
        if (Cursor == cursor) return;
        Cursor = cursor;
        if (hovering)
            memoryTip.Show("左键单击清理内存", this, LogicalToDeviceUnits(MemoryLeft), -LogicalToDeviceUnits(28), 5000);
        else
            memoryTip.Hide(this);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        bool clean = !dragging && dragOffset is Point start && InMemoryBlock(start) && InMemoryBlock(e.Location);
        dragOffset = null;
        if (clean && cleanupStatus == null) CleanMemory();
        else SetMemoryHover(InMemoryBlock(e.Location));
    }

    bool InMemoryBlock(Point point)
    {
        // 绘制使用 250 像素的逻辑宽度，点击位置按实际 DPI 换算。
        float x = point.X * 250f / ClientSize.Width;
        return ClientRectangle.Contains(point) && x >= MemoryLeft && x < MemoryLeft + MemoryWidth;
    }

    async void CleanMemory()
    {
        cleanupStatus = "清理中";
        Invalidate();
        try
        {
            int count = await Task.Run(MemoryCleaner.Trim);
            cleanupStatus = count > 0 ? "已清理" : "未清理";
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine(ex);
            cleanupStatus = "失败";
        }
        if (IsDisposed) return;
        Invalidate();
        await Task.Delay(1200);
        cleanupStatus = null;
        if (!IsDisposed) Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.ScaleTransform(Width / 250f, Height / 39f);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        void Block(int x, int width, int color, string title, string value)
        {
            using var brush = new SolidBrush(Color.FromArgb(color | unchecked((int)0xff000000)));
            g.FillRectangle(brush, x, 0, width, 39);
            g.DrawString(title, font, Brushes.White, new RectangleF(x, 2, width, 18), format);
            g.DrawString(value, font, Brushes.White, new RectangleF(x, 19, width, 18), format);
        }

        Block(0, 40, 0x269fbe, "CPU", reading.Cpu);
        Block(MemoryLeft, MemoryWidth, 0x8bc34a, "内存", cleanupStatus ?? reading.Memory);
        Block(80, 40, 0xff901a, "显卡", reading.Gpu);
        Block(120, 55, 0x42b8e4, "硬盘", reading.Disk);
        using var yellow = new SolidBrush(Color.FromArgb(255, 202, 0));
        g.FillRectangle(yellow, 175, 0, 75, 39);
        foreach (int y in new[] { 11, 28 })
        {
            bool up = y == 11;
            int direction = up ? 1 : -1;
            g.FillPolygon(Brushes.White, [new Point(182, y - 5 * direction), new(177, y),
                new(180, y), new(180, y + 5 * direction), new(184, y + 5 * direction), new(184, y), new(187, y)]);
            format.Alignment = StringAlignment.Far;
            g.DrawString(up ? reading.Upload : reading.Download, font, Brushes.White, new RectangleF(188, y - 9, 57, 18), format);
        }
    }
}
