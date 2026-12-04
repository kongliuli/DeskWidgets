using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace DeskWidgets;

public sealed class ComponentCenter : Window
{
    private readonly WidgetManager manager;
    private readonly TextBox search = new()
    {
        Name = "ComponentSearch",
        Height = 36,
        Padding = new Thickness(34, 0, 30, 0),
        ToolTip = "搜索组件名称、功能或目录",
        VerticalContentAlignment = VerticalAlignment.Center,
        BorderThickness = new Thickness(0),
        Background = Brushes.Transparent,
        CaretBrush = Brush("#7DD3FC"),
        SelectionBrush = Brush("#38BDF8")
    };
    private readonly TextBlock searchPlaceholder = new()
    {
        Text = "搜索组件名称、功能或运行实例…",
        Foreground = Brush("#6E859E"),
        FontSize = 12,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(35, 0, 0, 0),
        IsHitTestVisible = false
    };
    private readonly Button clearSearchButton = new()
    {
        Content = "×",
        Width = 24,
        Height = 24,
        Padding = new Thickness(0),
        FontSize = 14,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 6, 0),
        Visibility = Visibility.Collapsed,
        ToolTip = "清空搜索"
    };
    private readonly WrapPanel flow = new() { Name = "ComponentFlow", Margin = new Thickness(-7, 4, -7, 0) };
    private readonly TextBlock summary = new();
    private readonly StackPanel filters = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel presetSlotsPanel = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel screenPickerPanel = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private int? selectedScreenIndex = 0;
    private readonly ScrollViewer scroll;
    private readonly Style cardStyle;
    private readonly Style cardActiveStyle;
    private string filter = "全部";

    private static SolidColorBrush Brush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush AlphaBrush(string hex, byte alpha)
    {
        var baseColor = ((SolidColorBrush)new BrushConverter().ConvertFromString(hex)!).Color;
        var brush = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();
        return brush;
    }

    private static readonly Brush TextPrimary = Brush("#F1F7FD");
    private static readonly Brush TextMuted = Brush("#8FA6BF");
    private static readonly Brush TextSubtle = Brush("#6D849E");
    private static readonly Brush AccentBlue = Brush("#7DD3FC");
    private static readonly Brush AccentMint = Brush("#5EEAD4");

    public ComponentCenter(WidgetManager manager)
    {
        this.manager = manager;
        NameScope.SetNameScope(this, new NameScope());
        RegisterName("ComponentSearch", search);
        RegisterName("ComponentFlow", flow);
        RegisterName("ComponentFilters", filters);

        Title = "DeskWidgets · 组件中心";
        Width = 1100;
        Height = 800;
        MinWidth = 700;
        MinHeight = 500;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI");
        FontSize = 12;
        Foreground = TextPrimary;
        Background = CreateWindowBackground();
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/assets/deskwidgets.ico"));
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // BGR for #0B1320 (R=11, G=19, B=32) + Win11 Mica
            Win32Interop.EnableDarkTitleBar(hwnd, (32 << 16) | (19 << 8) | 11, enableMica: true);
        };

        Resources.Add(typeof(Button), XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Button">
              <Setter Property="Foreground" Value="#E6F1FC"/>
              <Setter Property="Background" Value="#1E2D40"/>
              <Setter Property="BorderBrush" Value="#31465F"/>
              <Setter Property="BorderThickness" Value="1"/>
              <Setter Property="Padding" Value="12,7"/>
              <Setter Property="Cursor" Value="Hand"/>
              <Setter Property="FontWeight" Value="Medium"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="Button">
                    <Border x:Name="Frame" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            CornerRadius="9"
                            Padding="{TemplateBinding Padding}">
                      <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                      <Trigger Property="IsMouseOver" Value="True">
                        <Setter TargetName="Frame" Property="Background" Value="#2A405B"/>
                        <Setter TargetName="Frame" Property="BorderBrush" Value="#4D6D91"/>
                      </Trigger>
                      <Trigger Property="IsKeyboardFocused" Value="True">
                        <Setter TargetName="Frame" Property="BorderBrush" Value="#7DD3FC"/>
                      </Trigger>
                      <Trigger Property="IsPressed" Value="True">
                        <Setter TargetName="Frame" Property="Opacity" Value="0.78"/>
                      </Trigger>
                      <Trigger Property="IsEnabled" Value="False">
                        <Setter TargetName="Frame" Property="Opacity" Value="0.4"/>
                      </Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """));

        Resources.Add(typeof(ScrollBar), XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                   xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                   TargetType="ScrollBar">
              <Setter Property="Width" Value="8"/>
              <Setter Property="MinWidth" Value="8"/>
              <Setter Property="Background" Value="Transparent"/>
              <Setter Property="Template">
                <Setter.Value>
                  <ControlTemplate TargetType="ScrollBar">
                    <Grid Background="Transparent" Margin="2,4,0,4">
                      <Track x:Name="PART_Track" IsDirectionReversed="True">
                        <Track.Thumb>
                          <Thumb>
                            <Thumb.Template>
                              <ControlTemplate TargetType="Thumb">
                                <Border x:Name="ThumbBar" Background="#364C66" CornerRadius="4"/>
                                <ControlTemplate.Triggers>
                                  <Trigger Property="IsMouseOver" Value="True">
                                    <Setter TargetName="ThumbBar" Property="Background" Value="#527396"/>
                                  </Trigger>
                                  <Trigger Property="IsDragging" Value="True">
                                    <Setter TargetName="ThumbBar" Property="Background" Value="#7DD3FC"/>
                                  </Trigger>
                                </ControlTemplate.Triggers>
                              </ControlTemplate>
                            </Thumb.Template>
                          </Thumb>
                        </Track.Thumb>
                      </Track>
                    </Grid>
                  </ControlTemplate>
                </Setter.Value>
              </Setter>
            </Style>
            """));

        cardStyle = (Style)XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Border">
              <Setter Property="Background">
                <Setter.Value>
                  <LinearGradientBrush StartPoint="0,0" EndPoint="0.2,1">
                    <GradientStop Color="#162233" Offset="0"/>
                    <GradientStop Color="#111B2A" Offset="1"/>
                  </LinearGradientBrush>
                </Setter.Value>
              </Setter>
              <Setter Property="BorderBrush" Value="#25364C"/>
              <Style.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                  <Setter Property="Background">
                    <Setter.Value>
                      <LinearGradientBrush StartPoint="0,0" EndPoint="0.2,1">
                        <GradientStop Color="#1C2C42" Offset="0"/>
                        <GradientStop Color="#152235" Offset="1"/>
                      </LinearGradientBrush>
                    </Setter.Value>
                  </Setter>
                  <Setter Property="BorderBrush" Value="#436083"/>
                </Trigger>
              </Style.Triggers>
            </Style>
            """);

        cardActiveStyle = (Style)XamlReader.Parse("""
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="Border">
              <Setter Property="Background">
                <Setter.Value>
                  <LinearGradientBrush StartPoint="0,0" EndPoint="0.2,1">
                    <GradientStop Color="#1A2C40" Offset="0"/>
                    <GradientStop Color="#122031" Offset="1"/>
                  </LinearGradientBrush>
                </Setter.Value>
              </Setter>
              <Setter Property="BorderBrush" Value="#355A74"/>
              <Style.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                  <Setter Property="Background">
                    <Setter.Value>
                      <LinearGradientBrush StartPoint="0,0" EndPoint="0.2,1">
                        <GradientStop Color="#20364E" Offset="0"/>
                        <GradientStop Color="#16283D" Offset="1"/>
                      </LinearGradientBrush>
                    </Setter.Value>
                  </Setter>
                  <Setter Property="BorderBrush" Value="#5893B5"/>
                </Trigger>
              </Style.Triggers>
            </Style>
            """);

        search.Foreground = TextPrimary;

        var root = new DockPanel { Margin = new Thickness(28, 22, 28, 16) };
        Content = root;

        // 顶部 Hero 栏：品牌 + 标题 + 右侧全局操作
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 18) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var globalActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(globalActions, Dock.Right);
        globalActions.Children.Add(ActionButton("\uE8A9", "从右侧排列", manager.ArrangeFromRight));
        globalActions.Children.Add(ActionButton("\uE921", "全部缩到最小", manager.ShrinkAll, new Thickness(8, 0, 0, 0)));
        header.Children.Add(globalActions);

        var brandWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var brandBadge = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(13),
            Background = AlphaBrush("#38BDF8", 28),
            BorderBrush = AlphaBrush("#7DD3FC", 75),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 14, 0),
            Child = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/assets/deskwidgets-mark.png")),
                Width = 30,
                Height = 30,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        brandWrap.Children.Add(brandBadge);

        var titleCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var mainTitle = Text("组件中心", 24, TextPrimary);
        mainTitle.FontWeight = FontWeights.SemiBold;
        titleRow.Children.Add(mainTitle);

        summary.FontSize = 11;
        summary.Foreground = AccentBlue;
        summary.VerticalAlignment = VerticalAlignment.Center;
        var summaryPill = new Border
        {
            Background = AlphaBrush("#38BDF8", 24),
            BorderBrush = AlphaBrush("#7DD3FC", 60),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(12, 3, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = summary
        };
        titleRow.Children.Add(summaryPill);
        titleCol.Children.Add(titleRow);

        var subtitle = Text("桌面小组件统一管理 · 独立多开实例 · 关闭后自动驻留托盘", 12, TextMuted);
        subtitle.Margin = new Thickness(0, 3, 0, 0);
        titleCol.Children.Add(subtitle);
        brandWrap.Children.Add(titleCol);
        header.Children.Add(brandWrap);

        // 布局方案 01-05 快捷条（支持按屏幕独立应用 & 覆盖保存）
        var presetBar = new Border
        {
            Background = AlphaBrush("#142235", 190),
            BorderBrush = Brush("#243952"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 10)
        };
        DockPanel.SetDock(presetBar, Dock.Top);
        root.Children.Add(presetBar);

        var presetDock = new DockPanel();
        presetBar.Child = presetDock;
        DockPanel.SetDock(presetSlotsPanel, Dock.Right);
        presetDock.Children.Add(presetSlotsPanel);

        var presetLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var presetTitle = Text("布局方案", 12, AccentBlue);
        presetTitle.FontWeight = FontWeights.SemiBold;
        presetTitle.VerticalAlignment = VerticalAlignment.Center;
        presetTitle.Margin = new Thickness(0, 0, 10, 0);
        presetLeft.Children.Add(presetTitle);
        presetLeft.Children.Add(screenPickerPanel);
        presetDock.Children.Add(presetLeft);

        // 控制条：玻璃搜索框 + 分段筛选胶囊
        var controlBar = new Border
        {
            Background = AlphaBrush("#162436", 190),
            BorderBrush = Brush("#24374E"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 14)
        };
        DockPanel.SetDock(controlBar, Dock.Top);
        root.Children.Add(controlBar);

        var toolbar = new DockPanel();
        controlBar.Child = toolbar;

        var filterShell = new Border
        {
            Background = Brush("#0E1826"),
            BorderBrush = Brush("#22344A"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center
        };
        filterShell.Child = filters;
        DockPanel.SetDock(filterShell, Dock.Right);
        toolbar.Children.Add(filterShell);

        foreach (string label in new[] { "全部", "已开启", "未开启" })
        {
            var pill = Button(label, () => { filter = label; Refresh(); }, margin: new Thickness(2, 0, 2, 0));
            pill.Tag = label;
            pill.Padding = new Thickness(14, 6, 14, 6);
            pill.BorderThickness = new Thickness(0);
            filters.Children.Add(pill);
        }

        // 搜索框容器
        var searchShell = new Border
        {
            Width = 340,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brush("#0E1826"),
            BorderBrush = Brush("#283D56"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };
        var searchGrid = new Grid();
        var searchIcon = new Path
        {
            Data = Geometry.Parse("M11,4 A7,7 0 1 0 11,18 A7,7 0 1 0 11,4 M16.2,16.2 L20.5,20.5"),
            Stroke = TextMuted,
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            IsHitTestVisible = false
        };
        clearSearchButton.Background = Brushes.Transparent;
        clearSearchButton.BorderThickness = new Thickness(0);
        clearSearchButton.Foreground = TextMuted;
        clearSearchButton.Click += (_, _) => { search.Clear(); search.Focus(); };
        searchGrid.Children.Add(searchIcon);
        searchGrid.Children.Add(searchPlaceholder);
        searchGrid.Children.Add(search);
        searchGrid.Children.Add(clearSearchButton);
        searchShell.Child = searchGrid;
        toolbar.Children.Add(searchShell);

        search.GotKeyboardFocus += (_, _) => searchShell.BorderBrush = AccentBlue;
        search.LostKeyboardFocus += (_, _) => searchShell.BorderBrush = Brush("#283D56");

        // 底部提示栏
        var footerBar = new DockPanel { Margin = new Thickness(2, 12, 2, 0) };
        DockPanel.SetDock(footerBar, Dock.Bottom);
        root.Children.Add(footerBar);
        var footerLeft = Text("提示：输入关键词按 Enter 可快速打开首个匹配组件", 11, TextSubtle);
        var footerRight = Text("每张卡片独立保存配置 · 双击桌面图标或托盘可随时唤起", 11, TextSubtle);
        DockPanel.SetDock(footerRight, Dock.Right);
        footerBar.Children.Add(footerRight);
        footerBar.Children.Add(footerLeft);

        scroll = new ScrollViewer
        {
            Content = flow,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 4, 0)
        };
        root.Children.Add(scroll);

        scroll.SizeChanged += (_, _) => LayoutCards();
        scroll.ScrollChanged += (_, e) => { if (e.ViewportWidthChange != 0) LayoutCards(); };
        search.TextChanged += (_, _) =>
        {
            bool hasText = !string.IsNullOrEmpty(search.Text);
            searchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            clearSearchButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && flow.Children.OfType<Border>().FirstOrDefault()?.Tag is WidgetDefinition definition)
                manager.Wake(definition);
            else if (e.Key == Key.Escape && !string.IsNullOrEmpty(search.Text))
                search.Clear();
        };

        Loaded += (_, _) => search.Focus();
        manager.Changed += Refresh;
        Closed += (_, _) => manager.Changed -= Refresh;
        Refresh();
    }

    private static Brush CreateWindowBackground()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(11, 19, 32), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(15, 25, 41), 0.45));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(9, 15, 26), 1.0));
        brush.Freeze();
        return brush;
    }

    private static TextBlock Text(string value, double size = 12, Brush? color = null) => new()
    {
        Text = value,
        FontSize = size,
        Foreground = color ?? TextPrimary,
        TextWrapping = TextWrapping.Wrap
    };

    private Button Button(string label, Action action, Thickness? margin = null)
    {
        var button = new Button { Content = label, Margin = margin ?? new Thickness(0) };
        button.Click += (_, _) => { try { action(); } catch (Exception error) { App.Report(error); } };
        return button;
    }

    private Button ActionButton(string glyph, string label, Action action, Thickness? margin = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            Foreground = AccentBlue,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        });
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });
        var button = new Button
        {
            Content = panel,
            Margin = margin ?? new Thickness(0),
            Padding = new Thickness(12, 8, 13, 8),
            Background = AlphaBrush("#1E3148", 210),
            BorderBrush = Brush("#314965")
        };
        button.Click += (_, _) => { try { action(); } catch (Exception error) { App.Report(error); } };
        return button;
    }

    private Button IconButton(string glyph, string label, Action action, bool danger = false)
    {
        var button = Button(glyph, action, new Thickness(4, 0, 0, 0));
        button.FontFamily = new FontFamily("Segoe MDL2 Assets");
        button.FontSize = 11;
        button.Padding = new Thickness(6);
        button.MinWidth = 26;
        button.MinHeight = 26;
        button.Background = AlphaBrush("#1C2C40", 200);
        button.BorderBrush = Brush("#2B4058");
        if (danger) button.Foreground = Brush("#FCA5A5");
        button.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    private static (string Name, string Description, string Detail, string Glyph, string Color) Presentation(WidgetDefinition d) => d.Directory switch
    {
        "world-clock" => ("世界时钟", "每张卡片独立选择地区", "UTC / 北京 / 纽约 / 洛杉矶\n下拉切换，多实例独立保存", "\uE917", "#7DD3FC"),
        "clock-beijing" => ("北京时间", "与国内的日常保持同步", "Asia / Shanghai\nUTC+8 中国标准时间", "\uE917", "#F3C78E"),
        "clock-new-york" => ("纽约 · 美东", "自动适应美国夏令时", "America / New York\nEST / EDT 自动切换", "\uE917", "#B8B8F3"),
        "clock-los-angeles" => ("洛杉矶 · 美西", "太平洋时区的独立时钟", "America / Los Angeles\nPST / PDT 自动切换", "\uE917", "#E2A8CE"),
        "weather-card" => ("天气", "每张卡片独立选择城市", "新建时选择地区，可搜索全球城市\n实时预报与程序化动态背景", "\uE753", "#7CC8F8"),
        "weather" => ("简约天气", "轻量天气与城市背景", "当前温度与天气\n支持城市切换", "\uE706", "#7CC8F8"),
        "almanac" => ("黄历", "公历、农历与传统日历", "日期与节气\n随卡片尺寸调整信息量", "\uE787", "#E5D399"),
        "system-monitor" => ("系统监控", "CPU、GPU 与内存使用情况", "进度条 / 雷达 / 圆环 / 折线\n按需启用指标", "\uE9D9", "#6EE7B7"),
        "egress-ip" => ("出口 IP 检测", "公网出口与多来源网络分类", "机房、住宅和代理标志\n各来源评分与 Cloudflare 出口", "\uE774", "#67E8F9"),
        "audio-control" => ("音量与电平", "系统音量与输出峰值", "音量调节与静音\n数字信号电平 dBFS", "\uE767", "#A5B4FC"),
        "clipboard-cache" => ("剪贴板缓存", "收藏置顶、分类筛选与一键复制", "文本 / 链接 / 图片分类筛选\n收藏条目清空时自动保留", "\uE70B", "#5EEAD4"),
        "notes" => ("轻量便签", "把临时想法留在桌面", "纯文本自动保存\n每个实例独立记录", "\uE70B", "#FCD34D"),
        "countdown" => ("日程倒计时", "给重要时刻留一个位置", "本地日程与倒计时\n多开可记录不同事件", "\uE787", "#86EFAC"),
        "media-player" => ("媒体播放", "系统公开的当前播放会话", "标题、作者与播放状态\n上一首 / 播放暂停 / 下一首", "\uE8D6", "#C4B5FD"),
        "focus-timer" => ("专注与短待办", "留一段时间给重要的事", "专注目标与计时\n支持暂停、继续和恢复", "\uE916", "#FDBA74"),
        "workspace-launcher" => ("工作区入口", "常用目录与网址一步打开", "文件夹 / 快捷方式 / 网页\n自定义你的工作入口", "\uE8B7", "#93C5FD"),
        "google-quota" => ("AI 配额监控", "Antigravity / Google / Codex 分卡或聚合监控", "支持安全定时刷新、重置倒计时与多源切换\n内置独立账号登录采集器", "\uE9D2", "#5EEAD4"),
        "dev-ports" => ("本地端口雷达", "实时扫描本机开发监听端口与进程", "一键浏览器打开 localhost\n支持二次确认安全停止开发进程", "\uE968", "#7DD3FC"),
        "awake-toggle" => ("防休眠开关", "临时阻止系统休眠与屏幕熄灭", "30m / 1h / 2h / 持续一键切换\n到期或退出程序自动还原电源策略", "\uE708", "#FCD34D"),
        "api-balance" => ("AI API 余额", "DeepSeek / OpenRouter / 硅基流动只读余额", "官方公开只读 API 实时查询\nAPI Key 仅保存在本机隔离目录", "\uE8C7", "#6EE7B7"),
        "dev-tools" => ("离线开发百宝箱", "时间戳、UUID、JSON 与编解码离线小工具", "纯离线零后台常驻开销\n一键转换、格式化校验与复制", "\uE90F", "#C4B5FD"),
        _ => (d.Name, "本地扩展组件", $"默认尺寸 {d.Width:0} × {d.Height:0}\n支持独立实例", "\uE80A", "#93C5FD")
    };

    private static FrameworkElement CategoryIcon(string glyph, string color)
    {
        string path = glyph switch
        {
            "\uE917" => "M12,2 A10,10 0 1 1 11.99,2 M12,6 V12 L16,14",
            "\uE753" => "M6,18 C0,18 1,10 6,10 C6,2 18,2 19,10 C25,10 25,18 19,18 Z",
            "\uE706" => "M12,6 A6,6 0 1 1 11.99,6 M12,1 V3 M12,21 V23 M1,12 H3 M21,12 H23 M4,4 L6,6 M18,18 L20,20 M4,20 L6,18 M18,6 L20,4",
            "\uE787" => "M3,5 H21 V22 H3 Z M3,10 H21 M7,2 V7 M17,2 V7 M7,14 H10 M14,14 H17 M7,18 H10",
            "\uE9D9" => "M1,13 H5 L8,5 L12,20 L16,9 L19,13 H23",
            "\uE774" => "M12,2 A10,10 0 1 1 11.99,2 M12,2 C6,7 6,17 12,22 C18,17 18,7 12,2 M2,12 H22",
            "\uE767" => "M3,9 H7 L12,4 V20 L7,15 H3 Z M16,8 Q21,12 16,16 M19,4 Q27,12 19,20",
            "\uE70B" => "M5,2 H19 V22 H5 Z M8,7 H16 M8,11 H16 M8,15 H16 M8,19 H12",
            "\uE8D6" => "M8,17 V5 L21,2 V14 M8,5 L21,2 M8,17 C8,22 1,22 1,18 C1,15 8,14 8,17 M21,14 C21,19 14,19 14,15 C14,12 21,11 21,14",
            "\uE916" => "M9,2 H15 M12,2 V5 M12,5 A8,8 0 1 1 11.99,5 M12,8 V13 L15,15 M18,5 L20,3",
            "\uE8B7" => "M2,6 H10 L13,9 H22 V21 H2 Z M2,6 V3 H10 L13,6 H22 V9",
            "\uE9D2" => "M4,18 A8,8 0 1 1 20,18 M12,15 L17,9 M8,18 H16",
            "\uE968" => "M4,6 H20 V18 H4 Z M8,10 L11,12 L8,14 M13,14 H16",
            "\uE708" => "M12,3 A9,9 0 1 0 21,12 A7,7 0 1 1 12,3",
            "\uE8C7" => "M3,7 H21 V19 H3 Z M3,11 H21 M15,15 H18",
            "\uE90F" => "M14,6 L18,10 L10,18 L6,18 L6,14 Z M12,8 L16,12",
            _ => "M2,2 H10 V10 H2 Z M14,2 H22 V10 H14 Z M2,14 H10 V22 H2 Z M14,14 H22 V22 H14 Z"
        };
        var canvas = new Canvas { Width = 24, Height = 24 };
        canvas.Children.Add(new Path
        {
            Data = Geometry.Parse(path),
            Stroke = Brush(color),
            StrokeThickness = 1.75,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
        return new Viewbox
        {
            Width = 22,
            Height = 22,
            Child = canvas,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private void LayoutCards()
    {
        double available = Math.Max(300, scroll.ViewportWidth - 6);
        int columns = Math.Max(1, (int)(available / 316));
        double width = Math.Floor(available / columns) - 14;
        foreach (var card in flow.Children.OfType<Border>()) card.Width = width;
    }

    private void RefreshPresetsBar()
    {
        var screens = LayoutPresetStore.GetScreens();
        if (selectedScreenIndex.HasValue && selectedScreenIndex.Value >= screens.Length)
            selectedScreenIndex = 0;

        screenPickerPanel.Children.Clear();
        var targets = new (int? Index, string Label)[screens.Length + 1];
        for (int i = 0; i < screens.Length; i++) targets[i] = (i, screens[i].Label);
        targets[screens.Length] = (null, "全桌面");

        foreach (var t in targets)
        {
            bool active = selectedScreenIndex == t.Index;
            var btn = Button(t.Label, () => { selectedScreenIndex = t.Index; RefreshPresetsBar(); }, margin: new Thickness(0, 0, 4, 0));
            btn.Padding = new Thickness(8, 4, 8, 4);
            btn.FontSize = 11;
            btn.Background = active ? AlphaBrush("#38BDF8", 44) : AlphaBrush("#0E1826", 180);
            btn.BorderBrush = active ? AccentBlue : Brush("#24374E");
            btn.Foreground = active ? AccentBlue : TextMuted;
            screenPickerPanel.Children.Add(btn);
        }

        presetSlotsPanel.Children.Clear();
        foreach (var slot in manager.Presets.ListSlots())
        {
            bool hasData = slot.Items.Count > 0;
            var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0, 0, 0) };
            string label = hasData ? $"{slot.Slot:00} ({slot.Items.Count})" : $"{slot.Slot:00}";
            var applyBtn = Button(label, () => manager.ApplyLayoutPreset(slot.Slot, selectedScreenIndex));
            applyBtn.Padding = new Thickness(9, 4, 9, 4);
            applyBtn.FontSize = 11;
            applyBtn.ToolTip = hasData
                ? $"在当前选定目标应用 {slot.Name}（已存 {slot.Items.Count} 张卡片，保存于 {slot.SavedAt:HH:mm}）"
                : $"{slot.Name} 暂无存档，点击右侧「存」覆盖保存当前排版";
            applyBtn.Background = hasData ? AlphaBrush("#10B981", 30) : AlphaBrush("#162335", 160);
            applyBtn.BorderBrush = hasData ? AlphaBrush("#5EEAD4", 90) : Brush("#283C54");
            applyBtn.Foreground = hasData ? AccentMint : TextSubtle;

            var saveBtn = Button("存", () => manager.SaveLayoutPreset(slot.Slot, selectedScreenIndex), margin: new Thickness(2, 0, 0, 0));
            saveBtn.Padding = new Thickness(6, 4, 6, 4);
            saveBtn.FontSize = 10.5;
            saveBtn.ToolTip = $"将当前选定目标的排版覆盖保存到 {slot.Name}";
            saveBtn.Background = AlphaBrush("#1F3248", 180);
            saveBtn.BorderBrush = Brush("#334D6B");
            saveBtn.Foreground = TextMuted;

            group.Children.Add(applyBtn);
            group.Children.Add(saveBtn);
            presetSlotsPanel.Children.Add(group);
        }
    }

    private void Refresh()
    {
        RefreshPresetsBar();
        double offset = scroll.VerticalOffset;
        flow.Children.Clear();
        var definitions = manager.Catalog();
        var instances = manager.OpenWindows;
        int activeFamilies = definitions.Count(d => instances.Any(w => WidgetKinds.Family(w.State.WidgetName) == WidgetKinds.Family(d.Directory)));

        foreach (var choice in filters.Children.OfType<Button>())
        {
            string tag = choice.Tag as string ?? "";
            bool active = tag == filter;
            choice.Content = tag switch
            {
                "全部" => $"全部 ({definitions.Count})",
                "已开启" => $"已开启 ({activeFamilies})",
                "未开启" => $"未开启 ({definitions.Count - activeFamilies})",
                _ => tag
            };
            choice.Background = active ? AccentBlue : Brushes.Transparent;
            choice.Foreground = active ? Brush("#0B1726") : TextMuted;
            choice.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        string query = search.Text.Trim();
        foreach (var definition in definitions.OrderByDescending(d => instances.Any(w => WidgetKinds.Family(w.State.WidgetName) == WidgetKinds.Family(d.Directory))))
        {
            var p = Presentation(definition);
            var opened = instances.Where(w => WidgetKinds.Family(w.State.WidgetName) == WidgetKinds.Family(definition.Directory)).ToArray();
            bool isOpened = opened.Length > 0;
            string searchable = p.Name + " " + p.Description + " " + definition.Name + " " + definition.Directory + " " + p.Detail + " " + string.Join(" ", opened.Select(w => WidgetKinds.Context(w.State)));
            if (!searchable.Contains(query, StringComparison.OrdinalIgnoreCase) || (filter == "已开启" && !isOpened) || (filter == "未开启" && isOpened))
                continue;

            var cardBody = new StackPanel();

            // 卡片顶部主题色高光线
            var accentStrip = new Border
            {
                Height = 2.5,
                CornerRadius = new CornerRadius(15, 15, 0, 0),
                Background = new LinearGradientBrush(
                    AlphaBrush(p.Color, isOpened ? (byte)220 : (byte)110).Color,
                    AlphaBrush(p.Color, 18).Color,
                    0)
            };

            var inner = new StackPanel { Margin = new Thickness(16, 14, 16, 16) };
            cardBody.Children.Add(accentStrip);
            cardBody.Children.Add(inner);

            var card = new Border
            {
                Tag = definition,
                Margin = new Thickness(7),
                CornerRadius = new CornerRadius(15),
                BorderThickness = new Thickness(1),
                Style = isOpened ? cardActiveStyle : cardStyle,
                ClipToBounds = true,
                Child = cardBody
            };

            // 卡片头：图标 + 标题 + 状态胶囊
            var top = new DockPanel();
            inner.Children.Add(top);

            var badgeContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            badgeContent.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = isOpened ? AccentMint : TextSubtle,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            badgeContent.Children.Add(Text(isOpened ? $"运行中 {opened.Length}" : "未开启", 10.5, isOpened ? AccentMint : TextMuted));

            var badge = new Border
            {
                Background = isOpened ? AlphaBrush("#10B981", 34) : AlphaBrush("#334155", 90),
                BorderBrush = isOpened ? AlphaBrush("#5EEAD4", 80) : AlphaBrush("#64748B", 55),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 3, 9, 3),
                VerticalAlignment = VerticalAlignment.Top,
                Child = badgeContent
            };
            DockPanel.SetDock(badge, Dock.Right);
            top.Children.Add(badge);

            var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            title.Children.Add(new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(11),
                Background = AlphaBrush(p.Color, 32),
                BorderBrush = AlphaBrush(p.Color, 90),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 11, 0),
                Child = CategoryIcon(p.Glyph, p.Color)
            });

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var titleText = Text(p.Name, 15.5, TextPrimary);
            titleText.FontWeight = FontWeights.SemiBold;
            titleStack.Children.Add(titleText);
            var descText = Text(p.Description, 11, TextMuted);
            descText.Margin = new Thickness(0, 2, 0, 0);
            titleStack.Children.Add(descText);
            title.Children.Add(titleStack);
            top.Children.Add(title);

            // 特性亮点盒
            var detail = Text(p.Detail, 11.5, Brush(p.Color));
            detail.LineHeight = 20;
            inner.Children.Add(new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 12, 0, 11),
                CornerRadius = new CornerRadius(10),
                Background = AlphaBrush("#0B1422", 185),
                BorderBrush = AlphaBrush(p.Color, 38),
                BorderThickness = new Thickness(1),
                Child = detail
            });

            // 已运行实例列表
            for (int index = 0; index < opened.Length; index++)
            {
                var window = opened[index];
                var state = window.State;
                var row = new DockPanel();
                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                DockPanel.SetDock(actions, Dock.Right);
                row.Children.Add(actions);

                actions.Children.Add(IconButton("\uE8A7", "置顶显示此实例", () => { window.IsPinnedTop = true; window.Show(); WindowState = WindowState.Minimized; }));
                actions.Children.Add(IconButton(state.Locked ? "\uE72E" : "\uE785", state.Locked ? "解锁" : "锁定", () => { state.Locked = !state.Locked; window.ApplyLock(); manager.ScheduleSave(); }));
                actions.Children.Add(IconButton("\uE718", state.Topmost ? "沉到底层" : "置顶", () => window.IsPinnedTop = !window.IsPinnedTop));
                actions.Children.Add(IconButton("\uE72C", "重载此实例", window.Reload));
                actions.Children.Add(IconButton("\uE711", "关闭此实例", window.Close, danger: true));

                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                string instanceTitle = WidgetKinds.Context(state) is { Length: > 0 } label ? label : $"实例 {index + 1}";
                var nameLine = Text($"{instanceTitle}  ·  {state.Id[..Math.Min(4, state.Id.Length)]}", 11.5, TextPrimary);
                nameLine.FontWeight = FontWeights.Medium;
                info.Children.Add(nameLine);
                info.Children.Add(Text($"{state.Width:0} × {state.Height:0} · {(state.Topmost ? "置顶" : "桌面层")}{(state.Locked ? " · 已锁定" : "")}", 10, TextMuted));
                row.Children.Add(info);

                inner.Children.Add(new Border
                {
                    Padding = new Thickness(10, 7, 8, 7),
                    Background = AlphaBrush("#1D3045", 175),
                    BorderBrush = Brush("#2A415A"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(9),
                    Margin = new Thickness(0, 0, 0, 7),
                    Child = row
                });
            }

            // 底部主操作按钮
            var add = Button(isOpened ? "＋ 新建实例" : "＋ 打开组件", () => manager.OpenFromCatalog(definition));
            add.Margin = new Thickness(0, 3, 0, 0);
            add.Padding = new Thickness(12, 8, 12, 8);
            if (!isOpened)
            {
                add.Background = AlphaBrush(p.Color, 34);
                add.BorderBrush = AlphaBrush(p.Color, 120);
                add.Foreground = Brush(p.Color);
                add.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                add.Background = AlphaBrush("#22344A", 180);
                add.BorderBrush = Brush("#36506D");
            }
            inner.Children.Add(add);

            flow.Children.Add(card);
        }

        summary.Text = $"{definitions.Count} 种组件 · {instances.Count} 个运行中";
        if (flow.Children.Count == 0)
        {
            var emptyBox = new Border
            {
                Padding = new Thickness(28, 36, 28, 36),
                Margin = new Thickness(7),
                CornerRadius = new CornerRadius(14),
                Background = AlphaBrush("#162335", 180),
                BorderBrush = Brush("#273A52"),
                BorderThickness = new Thickness(1),
                Child = Text("没有匹配的组件，试试清空搜索词或切换上方筛选标签。", 13, TextMuted)
            };
            flow.Children.Add(emptyBox);
        }

        LayoutCards();
        scroll.ScrollToVerticalOffset(offset);
    }
}
