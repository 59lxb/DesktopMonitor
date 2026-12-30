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
    enum Metric { Cpu, CpuLoad, Memory, Gpu, GpuLoad, Disk, Fps, Upload, Download }

    static readonly Dictionary<Metric, (string Name, int Width)> metrics = new()
    {
        [Metric.Cpu] = ("处理器温度", 48),
        [Metric.CpuLoad] = ("处理器使用率", 48),
        [Metric.Memory] = ("内存占用", 40),
        [Metric.Gpu] = ("显卡温度", 40),
        [Metric.GpuLoad] = ("显卡使用率", 44),
        [Metric.Disk] = ("硬盘读写", 60),
        [Metric.Fps] = ("帧速", 40),
        [Metric.Upload] = ("网络上传", 60),
        [Metric.Download] = ("网络下载", 60)
    };

    const string SettingsKey = @"HKEY_CURRENT_USER\Software\DesktopMonitor";
    const string LayerValue = "WindowLayer";
    const string LayoutValue = "MetricOrder";
    readonly List<Metric> order = new(metrics.Keys);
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
    bool vertical;
    bool twoLines;
    const int BlockHeight = 39;
    readonly Dictionary<Metric, Rectangle> blocks = new();
    Size layoutSize;

    public MonitorWindow()
    {
        Text = "桌面监控";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        AutoScaleMode = AutoScaleMode.None;
        LoadSettings();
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
        var direction = new ToolStripMenuItem("排列方向");
        var horizontalItem = new ToolStripMenuItem("横排");
        var verticalItem = new ToolStripMenuItem("竖排");
        direction.DropDownItems.AddRange([horizontalItem, verticalItem]);
        direction.DropDownOpening += (_, _) =>
        {
            horizontalItem.Checked = !vertical;
            verticalItem.Checked = vertical;
        };
        horizontalItem.Click += (_, _) => SetDirection(false);
        verticalItem.Click += (_, _) => SetDirection(true);
        menu.Items.Add(direction);

        var lines = new ToolStripMenuItem("排数");
        var one = new ToolStripMenuItem("一排");
        var two = new ToolStripMenuItem("两排");
        lines.DropDownItems.AddRange([one, two]);
        lines.DropDownOpening += (_, _) =>
        {
            one.Checked = !twoLines;
            two.Checked = twoLines;
        };
        one.Click += (_, _) => SetLineCount(false);
        two.Click += (_, _) => SetLineCount(true);
        menu.Items.Add(lines);

        var display = new ToolStripMenuItem("显示项目");
        foreach (var (metric, info) in metrics)
        {
            var item = new ToolStripMenuItem(info.Name) { CheckOnClick = true };
            display.DropDownOpening += (_, _) => item.Checked = order.Contains(metric);
            item.Click += (_, _) =>
            {
                if (item.Checked) order.Add(metric);
                else order.Remove(metric);
                ApplyLayout();
                SaveSetting(LayoutValue, string.Join(",", order));
            };
            display.DropDownItems.Add(item);
        }
        display.DropDownItems.Add(new ToolStripSeparator());
        display.DropDownItems.Add("恢复默认布局", null, (_, _) =>
        {
            order.Clear();
            order.AddRange(metrics.Keys);
            vertical = twoLines = false;
            ApplyLayout();
            SaveSetting(LayoutValue, string.Join(",", order));
            SaveSetting("Vertical", 0);
            SaveSetting("TwoLines", 0);
        });
        menu.Items.Add(display);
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
            vertical = Registry.GetValue(SettingsKey, "Vertical", 0) is 1;
            twoLines = Registry.GetValue(SettingsKey, "TwoLines", 0) is 1;
            if (Registry.GetValue(SettingsKey, LayoutValue, null) is string saved)
            {
                // 空字符串表示全部隐藏，缺失或损坏的设置沿用默认布局。
                var selected = new List<Metric>();
                foreach (string name in saved.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    // 旧布局将上传和下载合并为 Network，按原位置展开。
                    if (name == "Network")
                    {
                        if (!selected.Contains(Metric.Upload)) selected.Add(Metric.Upload);
                        if (!selected.Contains(Metric.Download)) selected.Add(Metric.Download);
                        continue;
                    }
                    if (Enum.TryParse(name, out Metric metric) && metrics.ContainsKey(metric) && !selected.Contains(metric))
                        selected.Add(metric);
                }
                if (saved.Length == 0 || selected.Count > 0)
                {
                    order.Clear();
                    order.AddRange(selected);
                }
            }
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
        if (order.Count == 0)
        {
            menu.Show(MousePosition);
            return;
        }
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
        if (order.Count == 0) Hide();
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

    void SetDirection(bool value)
    {
        vertical = value;
        ApplyLayout();
        SaveSetting("Vertical", vertical ? 1 : 0);
    }

    void SetLineCount(bool value)
    {
        twoLines = value;
        ApplyLayout();
        SaveSetting("TwoLines", twoLines ? 1 : 0);
    }

    void ApplyLayout()
    {
        bool wasEmpty = blocks.Count == 0;
        SetMemoryHover(false);
        Region = null;
        // 以右下角为锚点，切换方向或排数后将窗口限制在当前屏幕工作区内。
        var area = Screen.FromControl(this).WorkingArea;
        int right = Right, bottom = Bottom;
        ResizeForDpi();
        if (order.Count == 0) Hide();
        else
        {
            Left = Math.Clamp(right - Width, area.Left, Math.Max(area.Left, area.Right - Width));
            Top = Math.Clamp(bottom - Height, area.Top, Math.Max(area.Top, area.Bottom - Height));
            if (wasEmpty) Show();
            UpdateEdgeFold();
            Invalidate();
        }
    }

    void ResizeForDpi()
    {
        blocks.Clear();
        if (order.Count == 0) return;
        // 两排时按项目数均分，奇数时第一排多一项。竖排按列从上往下排列。
        int lines = twoLines && order.Count > 1 ? 2 : 1;
        int firstCount = (order.Count + lines - 1) / lines;
        int[] widths = new int[lines];
        for (int i = 0; i < order.Count; i++)
        {
            int line = i / firstCount;
            int width = metrics[order[i]].Width;
            widths[line] = vertical ? Math.Max(widths[line], width) : widths[line] + width;
        }
        layoutSize = vertical ? new Size(widths.Sum(), firstCount * BlockHeight)
                              : new Size(widths.Max(), lines * BlockHeight);
        int offset = 0;
        for (int line = 0; line < lines; line++)
        {
            int start = line * firstCount;
            int count = Math.Min(firstCount, order.Count - start);
            int position = 0;
            int extra = layoutSize.Width - widths[line];
            for (int i = 0; i < count; i++)
            {
                var metric = order[start + i];
                // 将较短一排的剩余空间均分，避免空白和逐项取整造成的缝隙。
                int next = vertical ? (i + 1) * layoutSize.Height / count
                    : position + metrics[metric].Width + (i + 1) * extra / count - i * extra / count;
                blocks[metric] = vertical
                    ? new Rectangle(offset, position, widths[line], next - position)
                    : new Rectangle(position, line * BlockHeight, next - position, BlockHeight);
                position = next;
            }
            offset += widths[line];
        }
        ClientSize = new Size(LogicalToDeviceUnits(layoutSize.Width), LogicalToDeviceUnits(layoutSize.Height));
    }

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
        {
            var memory = blocks[Metric.Memory];
            memoryTip.Show("左键单击清理内存", this, LogicalToDeviceUnits(memory.X), LogicalToDeviceUnits(memory.Y - 28), 5000);
        }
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
        if (!blocks.TryGetValue(Metric.Memory, out var memory) || !ClientRectangle.Contains(point)) return false;
        return memory.Contains(point.X * layoutSize.Width / ClientSize.Width, point.Y * layoutSize.Height / ClientSize.Height);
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
        if (blocks.Count == 0) return;
        g.ScaleTransform(Width / (float)layoutSize.Width, Height / (float)layoutSize.Height);
        using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        void Block(Rectangle bounds, int color, string title, string value, float? percent = null)
        {
            using var brush = new SolidBrush(Color.FromArgb(color | unchecked((int)0xff000000)));
            g.FillRectangle(brush, bounds);
            if (percent is float level)
            {
                // 从顶部压暗未填充区域，底部保留原色。按实际区块高度计算，适配竖排布局。
                float emptyHeight = bounds.Height * (100 - level) / 100;
                using var shade = new SolidBrush(Color.FromArgb(135, Color.Black));
                g.FillRectangle(shade, bounds.X, bounds.Y, bounds.Width, emptyHeight);
            }
            int y = bounds.Y + (bounds.Height - BlockHeight) / 2;
            g.DrawString(title, font, Brushes.White, new RectangleF(bounds.X, y + 2, bounds.Width, 18), format);
            g.DrawString(value, font, Brushes.White, new RectangleF(bounds.X, y + 19, bounds.Width, 18), format);
        }

        string Percent(float? value) => value is null ? "--%" : $"{value:0}%";

        Metric? previous = null;
        foreach (var metric in order)
        {
            var bounds = blocks[metric];
            if (vertical ? bounds.Y == 0 : bounds.X == 0) previous = null;
            switch (metric)
            {
                case Metric.Cpu: Block(bounds, 0x269fbe, "处理器", reading.Cpu); break;
                case Metric.CpuLoad: Block(bounds, 0x207e99, previous == Metric.Cpu ? "占用" : "处理器", Percent(reading.CpuLoad), reading.CpuLoad); break;
                case Metric.Memory: Block(bounds, 0x8bc34a, "内存", cleanupStatus ?? Percent(reading.Memory), reading.Memory); break;
                case Metric.Gpu: Block(bounds, 0xff901a, "显卡", reading.Gpu); break;
                case Metric.GpuLoad: Block(bounds, 0xd66d0c, previous == Metric.Gpu ? "占用" : "显卡", Percent(reading.GpuLoad), reading.GpuLoad); break;
                case Metric.Disk: Block(bounds, 0x42b8e4, "硬盘", reading.Disk); break;
                case Metric.Fps: Block(bounds, 0x317eaf, "帧速", fps); break;
                case Metric.Upload: Block(bounds, 0x159b90, "上传", reading.Upload); break;
                case Metric.Download: Block(bounds, 0x09796f, "下载", reading.Download); break;
            }
            previous = metric;
        }
    }
}
