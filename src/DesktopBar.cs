using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class Brand
{
    internal const string Name = "DeskLink";
    static ImageSource cachedWpfIcon;
    static IntPtr smallHIcon;
    static IntPtr bigHIcon;
    static string cachedIcoPath;
    static readonly object iconLock = new object();

    internal static ImageSource LoadWindowIcon()
    {
        lock (iconLock)
        {
            if (cachedWpfIcon != null) return cachedWpfIcon;
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                {
                    if (s == null) return null;
                    using (var ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        ms.Position = 0;
                        var dec = new IconBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                        BitmapFrame best = dec.Frames[0];
                        foreach (var f in dec.Frames)
                            if (f.PixelWidth > best.PixelWidth) best = f;
                        best.Freeze();
                        cachedWpfIcon = best;
                        return cachedWpfIcon;
                    }
                }
            }
            catch { return null; }
        }
    }

    internal static void ApplyToWindow(Window w)
    {
        if (w == null) return;
        var ic = LoadWindowIcon();
        if (ic != null) w.Icon = ic;
    }

    static string EnsureIconFile()
    {
        if (!string.IsNullOrEmpty(cachedIcoPath) && File.Exists(cachedIcoPath)) return cachedIcoPath;
        try
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
            {
                if (s == null) return null;
                byte[] bytes;
                using (var ms = new MemoryStream()) { s.CopyTo(ms); bytes = ms.ToArray(); }
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeskLink");
                Directory.CreateDirectory(dir);
                string p = Path.Combine(dir, "desklink.ico");
                bool same = false;
                if (File.Exists(p))
                {
                    try
                    {
                        byte[] cur = File.ReadAllBytes(p);
                        if (cur.Length == bytes.Length)
                        {
                            same = true;
                            for (int i = 0; i < cur.Length; i++) if (cur[i] != bytes[i]) { same = false; break; }
                        }
                    }
                    catch { }
                }
                if (!same) File.WriteAllBytes(p, bytes);
                cachedIcoPath = p;
                return p;
            }
        }
        catch { return null; }
    }

    internal static IntPtr LoadWin32Icon(int size)
    {
        lock (iconLock)
        {
            if (size <= 20 && smallHIcon != IntPtr.Zero) return smallHIcon;
            if (size > 20 && bigHIcon != IntPtr.Zero) return bigHIcon;
            string p = EnsureIconFile();
            if (string.IsNullOrEmpty(p)) return IntPtr.Zero;
            IntPtr h = LoadImageW(IntPtr.Zero, p, 1, size, size, 0x0010); // IMAGE_ICON, LR_LOADFROMFILE
            if (size <= 20) smallHIcon = h;
            else bigHIcon = h;
            return h;
        }
    }

    internal static void StampViewerWindow(IntPtr hwnd, string machineName)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            IntPtr small = LoadWin32Icon(16);
            IntPtr big = LoadWin32Icon(32);
            if (small != IntPtr.Zero) SendMessage(hwnd, 0x0080, (IntPtr)0, small); // WM_SETICON ICON_SMALL
            if (big != IntPtr.Zero) SendMessage(hwnd, 0x0080, (IntPtr)1, big);     // WM_SETICON ICON_BIG
            string targetTitle = machineName + " · " + Name;
            SetWindowTextW(hwnd, targetTitle);
        }
        catch { }
    }

    internal static FrameworkElement BuildMiniLogo(double size)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Max(4, size * 0.26)),
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(0x55, 0xAC, 0xFF), 0),
                    new GradientStop(Color.FromRgb(0x04, 0x65, 0xDA), 1)
                },
                new Point(0.25, 0), new Point(0.6, 1))
        };
        var path = new System.Windows.Shapes.Path
        {
            Stroke = Brushes.White,
            StrokeThickness = 1.75,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Geometry.Parse("M2,0 L20,0 Q22,0 22,2 V13 Q22,15 20,15 H2 Q0,15 0,13 V2 Q0,0 2,0 Z M11,15 V19 M6,19 H16 M6,5 L9,8 6,11 M12,11 H16")
        };
        border.Child = new Viewbox
        {
            Width = size * 0.62,
            Height = size * 0.56,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = path
        };
        return border;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetWindowTextW(IntPtr hWnd, string text);
}

public sealed class DesktopBar : Window
{
    readonly Machine machine;
    readonly Process viewer;
    readonly Border pill;
    readonly Border handle;
    readonly DispatcherTimer timer;
    IntPtr viewerHwnd;
    IntPtr myHwnd;
    bool collapsed;

    const uint WM_COMMAND = 0x0111;
    const uint WM_CLOSE = 0x0010;

    // Preview constructor for Checks.exe visual inspection
    public DesktopBar(Machine m) : this(m, null, IntPtr.Zero) { }

    internal DesktopBar(Machine m, Process viewerProc, IntPtr initialHwnd)
    {
        machine = m;
        viewer = viewerProc;
        viewerHwnd = initialHwnd;

        Title = Brand.Name + " Control Bar";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;

        var host = new Grid { Margin = new Thickness(8, 4, 8, 8) };

        pill = new Border
        {
            Height = 36,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0xEC, 0x15, 0x1D, 0x2B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 0, 8, 0),
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 14, ShadowDepth = 3, Opacity = 0.32 }
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var logo = Brand.BuildMiniLogo(20);
        logo.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(logo);
        row.Children.Add(new TextBlock
        {
            Text = m.Name,
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = 170,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });
        row.Children.Add(new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        });

        row.Children.Add(MakeIconBtn("M1,5 V1 H5 M11,1 H15 V5 M15,11 V15 H11 M5,15 H1 V11 M4.5,4.5 L6.8,6.8 M11.5,4.5 L9.2,6.8 M11.5,11.5 L9.2,9.2 M4.5,11.5 L6.8,9.2", "自适应缩放", false, () => SendCmd(214)));
        row.Children.Add(MakeTextBtn("1:1", "原始比例 100%", () => SendCmd(213)));
        row.Children.Add(MakeIconBtn("M13,8 A5,5 0 1 1 11.4,4.3 M11.4,1.8 V4.8 H8.4", "刷新画面", false, () => SendCmd(205)));
        row.Children.Add(MakeIconBtn("M1.5,6 V1.5 H6 M10,1.5 H14.5 V6 M14.5,10 V14.5 H10 M6,14.5 H1.5 V10", "全屏切换（Ctrl+Alt+Shift+F 退出）", false, () => SendCmd(215)));
        row.Children.Add(MakeIconBtn("M8,10.5 V1.5 M4,5.5 L8,1.5 12,5.5 M2,10.5 V13.2 Q2,14.2 3,14.2 H13 Q14,14.2 14,13.2 V10.5", "传输文件 / 数据集", false, OpenTransfer));
        row.Children.Add(new Border
        {
            Width = 1,
            Height = 16,
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(4, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(MakeIconBtn("M3.5,10 L8,5.5 12.5,10", "收起顶部控制条", false, () => SetCollapsed(true)));
        row.Children.Add(MakeIconBtn("M3.5,3.5 L12.5,12.5 M12.5,3.5 L3.5,12.5", "断开连接", true, CloseViewer));

        pill.Child = row;
        host.Children.Add(pill);

        handle = new Border
        {
            Width = 56,
            Height = 14,
            CornerRadius = new CornerRadius(0, 0, 8, 8),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x15, 0x1D, 0x2B)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1, 0, 1, 1),
            Cursor = Cursors.Hand,
            ToolTip = "展开 DeskLink 控制条",
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L4.5,4 9,0"),
                Stroke = new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        handle.MouseLeftButtonUp += delegate { SetCollapsed(false); };
        host.Children.Add(handle);

        Content = host;

        if (viewer != null)
        {
            Loaded += delegate
            {
                myHwnd = new WindowInteropHelper(this).Handle;
                int exStyle = GetWindowLong(myHwnd, -20);
                SetWindowLong(myHwnd, -20, exStyle | 0x08000000 | 0x00000080); // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                SyncNow();
            };
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            timer.Tick += delegate { SyncNow(); };
            timer.Start();
            Closed += delegate { timer.Stop(); };
        }
    }

    Button MakeIconBtn(string pathData, string tip, bool danger, Action onClick)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(pathData),
            Stroke = danger ? new SolidColorBrush(Color.FromRgb(0xFF, 0xB4, 0xB4)) : new SolidColorBrush(Color.FromRgb(0xE6, 0xEE, 0xFA)),
            StrokeThickness = 1.55,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 15,
            Height = 15,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        return BuildPillButton(icon, tip, danger, onClick);
    }

    Button MakeTextBtn(string text, string tip, Action onClick)
    {
        var label = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0xEE, 0xFA)),
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        return BuildPillButton(label, tip, false, onClick);
    }

    Button BuildPillButton(object content, string tip, bool danger, Action onClick)
    {
        var btn = new Button
        {
            Content = content,
            Width = 28,
            Height = 26,
            Margin = new Thickness(1, 0, 1, 0),
            Cursor = Cursors.Hand,
            ToolTip = tip,
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        var tpl = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "Bg";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(danger ? Color.FromArgb(0xE0, 0xD9, 0x38, 0x38) : Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)), "Bg"));
        tpl.Triggers.Add(hover);
        var press = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        press.Setters.Add(new Setter(Border.BackgroundProperty,
            new SolidColorBrush(danger ? Color.FromArgb(0xFF, 0xB9, 0x26, 0x26) : Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF)), "Bg"));
        tpl.Triggers.Add(press);
        btn.Template = tpl;
        btn.Click += delegate { if (onClick != null) onClick(); };
        return btn;
    }

    void SetCollapsed(bool value)
    {
        collapsed = value;
        pill.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        handle.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        UpdateLayout();
        PositionBar();
    }

    void SendCmd(int id)
    {
        if (viewerHwnd == IntPtr.Zero) return;
        PostMessage(viewerHwnd, WM_COMMAND, (IntPtr)id, IntPtr.Zero);
        SetForegroundWindow(viewerHwnd);
    }

    void OpenTransfer()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--transfer " + machine.Id) { UseShellExecute = false }).Dispose();
        }
        catch { }
    }

    void CloseViewer()
    {
        if (viewerHwnd != IntPtr.Zero)
            PostMessage(viewerHwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    void SyncNow()
    {
        if (viewer == null) return;
        try
        {
            if (viewer.HasExited) { Close(); return; }
            viewer.Refresh();
            if (viewer.MainWindowHandle != IntPtr.Zero && viewer.MainWindowHandle != viewerHwnd)
                viewerHwnd = viewer.MainWindowHandle;
            if (viewerHwnd == IntPtr.Zero || !IsWindow(viewerHwnd)) return;

            var sb = new System.Text.StringBuilder(256);
            GetWindowTextW(viewerHwnd, sb, sb.Capacity);
            string curTitle = sb.ToString();
            string wantTitle = machine.Name + " · " + Brand.Name;
            if (curTitle != wantTitle)
                Brand.StampViewerWindow(viewerHwnd, machine.Name);

            IntPtr fg = GetForegroundWindow();
            bool active = !IsIconic(viewerHwnd) && (fg == viewerHwnd || fg == myHwnd);
            if (!active)
            {
                if (Visibility == Visibility.Visible) Visibility = Visibility.Hidden;
                return;
            }
            if (Visibility != Visibility.Visible) Visibility = Visibility.Visible;
            PositionBar();
        }
        catch { }
    }

    void PositionBar()
    {
        if (viewerHwnd == IntPtr.Zero) return;
        RECT rc;
        if (!GetClientRect(viewerHwnd, out rc)) return;
        POINT pt = new POINT { X = rc.Left, Y = rc.Top };
        if (!ClientToScreen(viewerHwnd, ref pt)) return;

        double scaleX = 1.0, scaleY = 1.0;
        var src = PresentationSource.FromVisual(this);
        if (src != null && src.CompositionTarget != null)
        {
            scaleX = src.CompositionTarget.TransformToDevice.M11;
            scaleY = src.CompositionTarget.TransformToDevice.M22;
        }
        double clientW = (rc.Right - rc.Left) / scaleX;
        double barW = ActualWidth > 0 ? ActualWidth : (collapsed ? 72 : 420);
        Left = pt.X / scaleX + (clientW - barW) / 2.0;
        Top = pt.Y / scaleY + (collapsed ? 0 : 4);
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hWnd, System.Text.StringBuilder s, int max);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
