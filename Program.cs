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
    readonly ToolStripMenuItem edgeFold = new("贴边折叠");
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
    bool waitForEdgeLeave;
    string? cleanupStatus;
    readonly ForegroundFps frameCounter = new();
    readonly System.Windows.Forms.Timer fpsTimer = new() { Interval = 250 };
    string fps = "--";
    const int MonitorWidth = 383;
    const int MemoryLeft = 84;
    const int MemoryWidth = 40;

    public MonitorWindow()
    {
        Text = "桌面监控";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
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
        menu.Items.Add(edgeFold);
        edgeFold.Click += (_, _) =>
        {
            edgeFold.Checked = !edgeFold.Checked;
            UpdateEdgeFold();
            SaveSetting("EdgeFold", edgeFold.Checked ? 1 : 0);
        };
        menu.Closed += (_, _) => UpdateEdgeFold();
        LoadSettings();
        menu.Items.Add(startup);
        menu.Items.Add("退出", null, (_, _) => Close());
        menu.Opening += (_, _) => UpdateStartup(false);
        startup.Click += (_, _) => UpdateStartup(true);
        ContextMenuStrip = menu;
        tray = new NotifyIcon { Text = Text, Icon = Icon, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => ToggleVisibility();
    }

    void LoadSettings()
    {
        try
        {
            layer = Registry.GetValue(SettingsKey, LayerValue, null) switch
            {
                nameof(WindowLayer.Normal) => WindowLayer.Normal,
                nameof(WindowLayer.Bottom) => WindowLayer.Bottom,
                _ => WindowLayer.Top
            };
            edgeFold.Checked = Registry.GetValue(SettingsKey, "EdgeFold", 0) is 1;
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
        SaveSetting(LayerValue, layer.ToString());
    }

    void SaveSetting(string name, object value)
    {
        try
        {
            Registry.SetValue(SettingsKey, name, value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show($"无法保存设置：{ex.Message}", Text);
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
        else
        {
            Region = null;
            Show();
        }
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
        _ = Task.Run(() => frameCounter.Run(token));
        fpsTimer.Tick += (_, _) =>
        {
            var value = frameCounter.Read();
            if (value == fps) return;
            fps = value;
            Invalidate();
        };
        fpsTimer.Start();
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
        fpsTimer.Dispose();
        stop.Cancel();
        // 正常退出时给采集线程留出关闭传感器的时间，驱动卡住时也能退出。
        if (sampling?.Wait(1500) != false) stop.Dispose();
        tray.Dispose();
        memoryTip.Dispose();
        menu.Dispose();
        font.Dispose();
        base.OnFormClosed(e);
    }

    void ResizeForDpi() => ClientSize = new Size(LogicalToDeviceUnits(MonitorWidth), LogicalToDeviceUnits(39));

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ResizeForDpi();
        UpdateEdgeFold();
    }

    void UpdateEdgeFold(bool dropped = false)
    {
        if (!edgeFold.Checked || !Visible || menu.Visible || dragOffset != null)
        {
            Region = null;
            return;
        }

        // 拖动时以鼠标所在屏幕为准。保留有符号距离，越过工作区边缘时也能吸附。
        var area = (dropped ? Screen.FromPoint(MousePosition) : Screen.FromControl(this)).WorkingArea;
        int left = Left - area.Left, right = area.Right - Right;
        int top = Top - area.Top, bottom = area.Bottom - Bottom;
        int distance = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
        if (distance > LogicalToDeviceUnits(8))
        {
            Region = null;
            return;
        }

        int x = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
        int y = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
        int strip = LogicalToDeviceUnits(5);
        Rectangle edge;
        if (distance == left || distance == right)
        {
            bool atLeft = distance == left;
            Location = new Point(atLeft ? area.Left : area.Right - Width, y);
            edge = new Rectangle(atLeft ? 0 : Width - strip, 0, strip, Height);
        }
        else
        {
            bool atTop = distance == top;
            Location = new Point(x, atTop ? area.Top : area.Bottom - Height);
            edge = new Rectangle(0, atTop ? 0 : Height - strip, Width, strip);
        }

        // 仅裁剪可见和可点击区域，保留完整窗口位置供悬停展开。
        // 松手时即使鼠标压在窄边上也先收起，等鼠标移出后再次进入才展开。
        var pointer = PointToClient(MousePosition);
        waitForEdgeLeave = dropped && edge.Contains(pointer);
        Region = !dropped && ClientRectangle.Contains(pointer) ? null : new Region(edge);
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (Region == null || waitForEdgeLeave) return;
        Region = null;
        Invalidate();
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
        waitForEdgeLeave = false;
        if (Region != null) return;
        UpdateEdgeFold();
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
        if (dragging)
        {
            UpdateEdgeFold(dropped: true);
            return;
        }
        if (clean && cleanupStatus == null) CleanMemory();
        else SetMemoryHover(InMemoryBlock(e.Location));
    }

    bool InMemoryBlock(Point point)
    {
        // 点击位置按绘制时的逻辑宽度换算。
        float x = point.X * (float)MonitorWidth / ClientSize.Width;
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
        if (Region != null)
        {
            g.Clear(Color.FromArgb(0x26, 0x9f, 0xbe));
            return;
        }
        g.ScaleTransform(Width / (float)MonitorWidth, Height / 39f);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        void Block(int x, int width, int color, string title, string value)
        {
            using var brush = new SolidBrush(Color.FromArgb(color | unchecked((int)0xff000000)));
            g.FillRectangle(brush, x, 0, width, 39);
            g.DrawString(title, font, Brushes.White, new RectangleF(x, 2, width, 18), format);
            g.DrawString(value, font, Brushes.White, new RectangleF(x, 19, width, 18), format);
        }

        Block(0, 40, 0x269fbe, "CPU", reading.Cpu);
        Block(40, 44, 0x207e99, "占用", reading.CpuLoad);
        Block(MemoryLeft, MemoryWidth, 0x8bc34a, "内存", cleanupStatus ?? reading.Memory);
        Block(124, 40, 0xff901a, "显卡", reading.Gpu);
        Block(164, 44, 0xd66d0c, "占用", reading.GpuLoad);
        Block(208, 60, 0x42b8e4, "硬盘", reading.Disk);
        Block(268, 40, 0x317eaf, "FPS", fps);
        using var yellow = new SolidBrush(Color.FromArgb(255, 202, 0));
        g.TranslateTransform(308, 0);
        g.FillRectangle(yellow, 0, 0, 75, 39);
        foreach (int y in new[] { 11, 28 })
        {
            bool up = y == 11;
            int direction = up ? 1 : -1;
            g.FillPolygon(Brushes.White, [new Point(7, y - 5 * direction), new(2, y),
                new(5, y), new(5, y + 5 * direction), new(9, y + 5 * direction), new(9, y), new(12, y)]);
            format.Alignment = StringAlignment.Far;
            g.DrawString(up ? reading.Upload : reading.Download, font, Brushes.White, new RectangleF(13, y - 9, 57, 18), format);
        }
    }
}
