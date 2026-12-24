using System.Windows.Media.Imaging;
using Microsoft.Win32;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using System.Windows.Shapes;
using Path = System.IO.Path;
using System.Diagnostics;
namespace Afterglow.Desktop;

internal sealed partial class Shell : Window
{
    readonly StudyBook studies;
    readonly Afterglow.Shared.TrialFeed? trial;
    readonly Settings settings;
    readonly Ledger db;
    readonly Engine engine;
    readonly string dir;
    readonly Action quit;
    readonly HashSet<(DateTime, string, string)> dismissed;
    readonly StackPanel body = new(), nav = new();
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly Grid host = new();
    readonly TextBlock status = new();
    readonly Border bubble = new() { CornerRadius = new(10), Padding = new(15, 10, 15, 10), Margin = new(16, 0, 16, 20), Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center };
    readonly System.Windows.Threading.DispatcherTimer bubbleTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly string[] names = ["概览", "应用活动", "历史账单", "自启动", "规则库", "设置", "单应用实测"];
    readonly string[] icons = ["\uE80F", "\uE71D", "\uE81C", "\uE7E8", "\uE8F1", "\uE713", "\uE9D9"];
    readonly Dictionary<string, Brush> colors = new();
    readonly List<NetworkLease> leases = Sessions.Leases;
    static class Sessions { internal static readonly List<NetworkLease> Leases = []; }
    Snapshot? current;
    int page;
    bool dark;
    string issue = "", appFilter = "", savedFilter = "";
    string? detail;
    DateTime drawn;
    Action? refreshDetail, refreshOptions;
    public void AllHistory(bool events = true) { historyId = null; timeline = events; alertsOnly = false; Go(2); }

    TextBlock? clock;
    string lastSummary = "";
    CancellationTokenSource closing = new();
    public Shell(Ledger data, Settings options, Engine monitor, Action finish, string folder, HashSet<(DateTime, string, string)> hidden, bool? darkOverride = null, StudyBook? studies = null, Afterglow.Shared.TrialFeed? feed = null)
    {
        this.studies = studies ?? new StudyBook(data); trial = feed;
        settings = options; db = data; engine = monitor; quit = finish; dir = folder; dismissed = hidden;
        Title = Program.Lab ? "余迹  ·  免安装实测版  0.3.2" : Program.ObservationOnly ? "余迹  ·  免安装观察版  0.2.0" : "余迹  ·  Afterglow";
        Width = Math.Min(1080, SystemParameters.WorkArea.Width * .92); Height = Math.Min(756, SystemParameters.WorkArea.Height * .92);
        MinWidth = 730; MinHeight = 500; WindowStartupLocation = WindowStartupLocation.CenterScreen;
        UseLayoutRounding = true; SnapsToDevicePixels = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"); FontSize = 13;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        dark = darkOverride ?? Registry.GetValue(@"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;
        foreach (var line in new[]{
         "Paper FFFFFF 20242D","Bg F6F8FC 15181E","Side EDF1F8 191D25","Ink 16243A F0F3F9","Dim 566880 AAB8CC","Line DDE5EF 333D4A","Blue 215BD0 98BBFF","Tint E0EBFF 283D60","On FFFFFF 112445",
         "Sea 057861 77DFC3","Mint E5F7F1 153A35","Gold 925309 FFCA81","Sand FEF3DF 423420","Red B84237 FF958A","Soft F3F6FA 272F3C","Clear 00FFFFFF 00000000"})
        {
            var a = line.Split(' '); var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + a[dark ? 2 : 1])); brush.Freeze(); colors[a[0]] = brush; Resources[a[0]] = brush;
        }
        Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(new Uri("/Afterglow;component/Theme.xaml", UriKind.Relative)));
        Foreground = C("Ink"); Background = C("Bg");
        SourceInitialized += (_, _) => { int mode = dark ? 1 : 0; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref mode, 4); };
        Closed += (_, _) => { closing.Cancel(); bubbleTimer.Stop(); };
        bubbleTimer.Tick += (_, _) => { bubbleTimer.Stop(); bubble.Visibility = Visibility.Collapsed; };
        var rail = new DockPanel { Background = C("Side"), Margin = new() };
        var brand = H(); brand.Margin = new(21, 24, 10, 28);
        var iconUri = new Uri("pack://application:,,,/Afterglow;component/Afterglow.ico");
        var icon = BitmapDecoder.Create(iconUri, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad)
            .Frames.OrderBy(f => Math.Abs(f.PixelWidth - 64)).First();
        Icon = icon;
        brand.Children.Add(new Image { Source = icon, Width = 34, Height = 34, Margin = new(0, 0, 10, 0) });
        brand.Children.Add(V(T("余迹", 18, "Ink", true), T("Afterglow", 11, "Dim")));
        DockPanel.SetDock(brand, Dock.Top); rail.Children.Add(brand);
        var bottom = V(); bottom.Margin = new(12, 0, 12, 16);
        var ctl = Btn("", () => Go(5), "Clear"); ctl.HorizontalContentAlignment = HorizontalAlignment.Left; ctl.Padding = new(10);
        status.Text = "正在检查"; status.FontSize = 12; status.Foreground = C("Dim"); status.TextWrapping = TextWrapping.Wrap;
        ctl.Content = V(T(Program.Lab ? "实测版  0.3.2" : Program.ObservationOnly ? "免安装观察版" : "监测状态", 12, "Ink", true), Gap(status, 4)); bottom.Children.Add(ctl);
        bottom.Children.Add(RailButton("完全退出", "\uE8BB", false, () =>
        {
            if (!leases.Any(x => x.Active) || Confirm("完全退出", "退出将解除当前所有临时联网限制并停止监测。继续吗？")) quit();
        }));
        DockPanel.SetDock(bottom, Dock.Bottom); rail.Children.Add(bottom);
        nav.Margin = new(12, 0, 12, 0); rail.Children.Add(new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var divider = new Border { Child = rail, BorderThickness = new(0, 0, 1, 0), BorderBrush = C("Line") };
        host.ColumnDefinitions.Add(new() { Width = new GridLength(176) }); host.ColumnDefinitions.Add(new());
        host.Children.Add(divider);
        body.Margin = new(30, 25, 30, 40); scroll.Content = body; Grid.SetColumn(scroll, 1); host.Children.Add(scroll);
        Grid.SetColumn(bubble, 1); bubble.Background = C("Ink"); host.Children.Add(bubble);
        host.Background = C("Bg"); Content = host; Go(0);
    }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);
    Brush C(string k) => colors[k];
    TextBlock T(string text, double size = 13, string color = "Ink", bool bold = false) => new() { Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = C(color), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    TextBlock Glyph(string glyph, string color = "Blue", int size = 17)
    {
        var b = T(glyph, size, color); b.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"); b.TextWrapping = TextWrapping.NoWrap; return b;
    }
    static StackPanel V(params UIElement[] kids) { var p = new StackPanel(); foreach (var kid in kids) p.Children.Add(kid); return p; }
    static StackPanel H(params UIElement[] kids) { var p = V(kids); p.Orientation = Orientation.Horizontal; p.VerticalAlignment = VerticalAlignment.Center; return p; }
    static TElement Gap<TElement>(TElement item, double y = 0, double x = 0) where TElement : FrameworkElement { item.Margin = new(x, y, 0, 0); return item; }
    static Grid Row(FrameworkElement main, FrameworkElement? right = null, FrameworkElement? left = null)
    {
        var g = new Grid(); g.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new()); g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (left != null) { left.VerticalAlignment = VerticalAlignment.Center; left.Margin = new(0, 0, 13, 0); g.Children.Add(left); }
        main.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(main, 1); g.Children.Add(main);
        if (right != null) { Grid.SetColumn(right, 2); right.VerticalAlignment = VerticalAlignment.Center; right.Margin = new(12, 0, 0, 0); g.Children.Add(right); }
        return g;
    }
    Border Panel(UIElement child, string fill = "Paper", double pad = 18, double radius = 14, bool line = true) => new() { Background = C(fill), Child = child, CornerRadius = new(radius), Padding = new(pad), BorderThickness = new(line ? 1 : 0), BorderBrush = C("Line") };
    Border Pill(string text, string fg = "Blue", string bg = "Tint") => new() { Child = T(text, 12, fg, true), Background = C(bg), Padding = new(10, 5, 10, 5), CornerRadius = new(8), VerticalAlignment = VerticalAlignment.Center };
    Button Btn(string caption, Action click, string bg = "Paper", string? fg = null)
    {
        var b = new Button { Content = caption, Background = C(bg), Foreground = C(fg ?? (bg == "Blue" ? "On" : "Ink")), BorderBrush = C(bg == "Paper" ? "Line" : "Clear") };
        b.Click += (_, _) => click(); return b;
    }
    Button RailButton(string name, string icon, bool active, Action action)
    {
        var b = Btn(name, action, active ? "Tint" : "Clear"); b.Margin = new(0, 0, 0, 5); b.Padding = new(13, 11, 6, 11); b.HorizontalContentAlignment = HorizontalAlignment.Left;
        string color = active ? "Blue" : "Dim"; b.Content = H(Glyph(icon, color), Gap(T(name, 14, color, active), 0, 13)); return b;
    }
    Button OpenRow(FrameworkElement child, Action click)
    {
        var b = Btn("", click, "Clear"); b.Content = child; b.HorizontalContentAlignment = HorizontalAlignment.Stretch; b.Padding = new(12, 11, 12, 11); return b;
    }
    WrapPanel Choices(params UIElement[] buttons)
    {
        var p = new WrapPanel(); foreach (FrameworkElement x in buttons) { x.Margin = new(0, 0, 8, 6); p.Children.Add(x); }
        return p;
    }
    void Heading(string title, string sub, FrameworkElement? right = null)
    {
        var titleBox = V(T(title, 24, "Ink", true)); if (sub.Length > 0) titleBox.Children.Add(Gap(T(sub, 13, "Dim"), 6));
        var r = Row(titleBox, right);
        r.Margin = new(0, 0, 0, 18); body.Children.Add(r);
    }
    void Section(string title, FrameworkElement? right = null) => body.Children.Add(Gap(Row(T(title, 16, "Ink", true), right), 21));
    void Add(FrameworkElement item, int margin = 12) => body.Children.Add(Gap(item, margin));
    void Tip(string message)
    {
        var t = T(message, 13, "Paper"); t.MaxWidth = 430; bubble.Child = t; bubble.Visibility = Visibility.Visible; bubbleTimer.Stop(); bubbleTimer.Start();
    }
    bool Confirm(string title, string message) => MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
    static string Bytes(long value)
    {
        double n = value; int i = 0; while (n >= 1024 && i < 4) { n /= 1024; i++; }
        return $"{n:0.#} {new[] { "B", "KiB", "MiB", "GiB", "TiB" }[i]}";
    }
    static string Stamp(DateTime d) => d.Date == DateTime.Today ? d.ToString("HH:mm:ss") : d.ToString("MM-dd HH:mm");
    public void Go(int p)
    {
        if (page != p) { savedFilter = ""; appFilter = ""; }
        page = p; detail = null; nav.Children.Clear(); clock = null;
        foreach (int i in Program.Lab ? new[] {0,1,6,2,3,4,5} : new[] {0,1,2,3,4,5}) { var index = i; nav.Children.Add(RailButton(names[i], icons[i], index == page, () => { if (index == 2) AllHistory(); else Go(index); })); }
        Draw(); scroll.ScrollToTop();
    }
    public void ShowProblem(string reason) { issue = reason; status.Text = "监测中断"; if (detail != null) refreshDetail?.Invoke(); else if (page == 0) Draw(); else refreshOptions?.Invoke(); }
    public void Accept(Snapshot value, string error)
    {
        issue = error; bool first = current == null; current = value;
        status.Text = value.Traffic.Available ? (value.Traffic.Incomplete ? "部分流量缺失" : "正在本机监测") : (Program.ObservationOnly ? "正在观察应用" : "流量统计未开启");
        status.ToolTip = value.Traffic.Status;
        if (clock != null) clock.Text = "更新于 " + value.Time.ToString("HH:mm:ss");
        bool expired = leases.RemoveAll(x => !x.Active) > 0;
        if (detail != null)
        {
            if (!IsMouseCaptureWithin) { if (expired || refreshDetail == null) Draw(); else refreshDetail(); }
            return;
        }
        refreshOptions?.Invoke();
        if (first && page < 3 || page == 0 && (expired || Summary() != lastSummary) || page == 1 && focusSearch?.IsKeyboardFocused != true && detail == null && (DateTime.Now - drawn).TotalSeconds > 12)
            if (!IsMouseCaptureWithin) Draw();
    }
    string Summary() => current == null ? "" : $"{current.Traffic.Status}:{current.Traffic.Incomplete}:{current.Notices.FirstOrDefault()?.At.Ticks}:{current.Frame.Apps.Count}:{Important()?.At.Ticks}:{current.Current.ContainsKey(Engine.Unknown)}:{current.Current.ContainsKey(Engine.Relay)}:{issue}";
    void Draw()
    {
        var pos = scroll.VerticalOffset; drawn = DateTime.Now; refreshDetail = null; refreshOptions = null; clock = null; focusSearch = null; body.Children.Clear();
        if (detail != null) ShowApp(detail);
        else switch (page) { case 0: Home(); break; case 1: Apps(); break; case 2: History(); break; case 3: Startups(); break; case 4: RulesPage(); break; case 5: Options(); break; case 6: StudyPage(); break; }
        scroll.ScrollToVerticalOffset(pos);
    }
}
