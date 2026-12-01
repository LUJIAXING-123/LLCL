using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinRT.Interop;
using LLCL.Core;
using LLCL.Pages;
using LLCL.Services;

namespace LLCL;

public sealed partial class MainWindow : Window
{
    private readonly nint _hwwnd;
    private readonly AppWindow _appWindow;
    private DesktopAcrylicBackdrop? _acrylic;
    private MicaBackdrop? _mica;

    private static MainWindow? _instance;

    /// <summary>当前主窗口（避免与 Window.Current 同名冲突）。</summary>
    public static MainWindow? Instance => _instance;

    public MainWindow()
    {
        InitializeComponent();
        _instance = this;
        _hwwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        _SetUpTitleBar();
        _TryApplyBackdrop();

        // 启动时初始化配置与目录：
        // 1. 确定可写的数据根（不可写时回退到 AppData）
        // 2. 读取配置（配置文件位于 LLCL 文件夹内）
        // 3. 应用自定义游戏目录后，再创建所有目录
        Paths.ResolveWritableRoot();
        LauncherConfig.Load();
        if (!string.IsNullOrWhiteSpace(LauncherConfig.Current.CustomMinecraftDir))
            Paths.SetMinecraftDir(LauncherConfig.Current.CustomMinecraftDir);
        Paths.EnsureAll();

        Title = LauncherInfo.DisplayVersion;
        RootGrid.Loaded += (_, _) =>
        {
            // 仅导航一次；不设置 SelectedItem，否则 SelectionChanged 会重复导航
            Navigate("home");
        };

        // 允许把整合包文件拖进窗口安装，与 PCL 的行为一致
        _EnableFileDrop();

        // 启动后台准备：EasyTier 内核检查 / 更新
        _ = AppServices.WarmupAsync(this);

        AppWindow.Closing += AppWindow_Closing;

        // 尺寸必须在窗口激活后设置，否则会被 XAML 初始尺寸覆盖
        Activated += MainWindow_Activated;
    }

    private void _SetInitialSize()
    {
        try
        {
            var work = _GetWorkArea();
            var workWidthPx = Math.Max(1, work.Right - work.Left);
            var workHeightPx = Math.Max(1, work.Bottom - work.Top);

            // 直接按物理像素取工作区的 94%（无需 DPI 换算，避免缩放失真）
            var widthPx = (int)(workWidthPx * 0.94);
            var heightPx = (int)(workHeightPx * 0.94);

            _appWindow.Resize(new Windows.Graphics.SizeInt32(widthPx, heightPx));
            _appWindow.Move(new Windows.Graphics.PointInt32(
                work.Left + (workWidthPx - widthPx) / 2,
                work.Top + (workHeightPx - heightPx) / 2));
        }
        catch (Exception ex)
        {
            Logger.Warn($"设置窗口尺寸失败: {ex.Message}");
        }
    }

    private static uint _GetMonitorDpi()
    {
        // 主显示器 DPI；失败时回退到系统 DPI
        try
        {
            var monitor = MonitorFromPoint(new _Point { X = 0, Y = 0 }, 1 /* MONITOR_DEFAULTTOPRIMARY */);
            if (monitor != 0 && GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0)
                return dpiX;
        }
        catch
        {
        }

        try { return GetDpiForWindow(GetDesktopWindow()); } catch { return 96; }
    }

    private struct _Point { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(_Point point, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetDesktopWindow();

    [System.Runtime.InteropServices.DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    private bool _sized;

    private void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_sized) return;
        _sized = true;
        _SetInitialSize();
    }

    private struct _Rect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SystemParametersInfo(uint action, uint param, out _Rect rect, uint winIni);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    /// <summary>工作区（不含任务栏），物理像素。</summary>
    private static _Rect _GetWorkArea()
    {
        var rect = new _Rect();
        // SPI_GETWORKAREA = 0x0030
        SystemParametersInfo(0x0030, 0, out rect, 0);
        return rect;
    }

    private void _SetUpTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        try
        {
            SetTitleBar(TitleBar);
        }
        catch
        {
        }

        _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        _appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        _appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        _appWindow.TitleBar.ButtonForegroundColor = null;
        _appWindow.TitleBar.ButtonHoverBackgroundColor = null;
        _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
    }

    private void _TryApplyBackdrop()
    {
        if (!LauncherConfig.Current.UseMica) return;

        try
        {
            if (!MicaController.IsSupported()) return;
            _mica = new MicaBackdrop { Kind = MicaKind.BaseAlt };
            SystemBackdrop = _mica;
        }
        catch
        {
            try
            {
                _acrylic = new DesktopAcrylicBackdrop();
                SystemBackdrop = _acrylic;
            }
            catch { }
        }
    }

    /// <summary>
    /// 页面缓存：切换标签时复用已有页面实例。
    /// 这样下载进度、列表滚动位置等界面状态不会丢，也避免重复订阅全局事件造成泄漏。
    /// </summary>
    private readonly Dictionary<string, Page> _pageCache = new();

    #region 拖入整合包安装

    /// <summary>可拖入并作为整合包安装的扩展名。</summary>
    private static readonly string[] ModpackExtensions = [".zip", ".mrpack", ".rar"];

    /// <summary>
    /// 开启整窗拖放。
    /// 只接受文件，且在拖入时按扩展名给出视觉反馈，
    /// 避免用户拖一个不相关的文件过来还以为会生效。
    /// </summary>
    private void _EnableFileDrop()
    {
        RootGrid.AllowDrop = true;

        const string caption = "安装整合包";

        RootGrid.DragOver += (_, e) =>
        {
            // DragOver 必须同步返回，这里只做开销最小的格式判断。
            // 真正的扩展名过滤放在 Drop 里异步完成——
            // 在这里同步等待 GetStorageItemsAsync 有死锁风险。
            var hasFiles = e.DataView.Contains(
                Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);

            e.AcceptedOperation = hasFiles
                ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy
                : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;

            e.DragUIOverride.Caption = caption;
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = true;
            e.Handled = true;
        };

        RootGrid.Drop += async (_, e) =>
        {
            try
            {
                e.Handled = true;

                var path = await _FirstModpackFileAsync(e.DataView);
                if (path is null)
                {
                    await ShowMessageAsync("无法安装",
                        "请拖入整合包文件（.zip / .mrpack / .rar）。");
                    return;
                }

                await _InstallDroppedModpackAsync(path);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "拖入整合包失败");
            }
        };
    }

    /// <summary>
    /// 从拖放数据里取第一个可安装的文件。不是文件或扩展名不符时返回 null。
    /// </summary>
    private static async Task<string?> _FirstModpackFileAsync(
        Windows.ApplicationModel.DataTransfer.DataPackageView view)
    {
        if (!view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            return null;

        var items = await view.GetStorageItemsAsync();

        foreach (var item in items)
        {
            if (item is not Windows.Storage.StorageFile file) continue;

            var extension = Path.GetExtension(file.Name).ToLowerInvariant();
            if (ModpackExtensions.Contains(extension))
                return file.Path;
        }

        return null;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var root = ContentFrame.XamlRoot;

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "知道了",
            XamlRoot = root
        };

        await dialog.ShowAsync();
    }

    /// <summary>
    /// 把拖入的整合包交给下载页，走下载队列安装，
    /// 同时切到下载页的任务列表让用户看到进度。
    /// </summary>
    private async Task _InstallDroppedModpackAsync(string path)
    {
        Logger.Info($"[拖入] 收到整合包：{path}");

        Navigate("download");

        if (_pageCache.TryGetValue("download", out var page) && page is DownloadPage download)
            await download.StartModpackInstallAsync(path);
    }

    #endregion

    public void Navigate(string tag)
    {
        if (!_pageCache.TryGetValue(tag, out var page) || page is null)
        {
            page = tag switch
            {
                "home" => new HomePage(),
                "download" => new DownloadPage(),
                "versions" => new VersionsPage(),
                "link" => new LinkPage(),
                "tools" => new ToolsPage(),
                "settings" => new SettingsPage(),
                "about" => new AboutPage(),
                _ => new HomePage()
            };
            _pageCache[tag] = page;
        }

        // 同一页面重复导航时直接返回，避免不必要的重建
        if (ReferenceEquals(ContentFrame.Content, page))
        {
            UpdateNavSelection(tag);
            return;
        }

        ContentFrame.Content = page;
        UpdateNavSelection(tag);
        PlayPageEntrance(page);
    }

    /// <summary>打开指定版本的设置页。</summary>
    public void ShowVersionSettings(string versionId, string returnTag = "versions")
    {
        var page = new VersionSettingsPage(versionId, returnTag);
        ContentFrame.Content = page;
        PlayPageEntrance(page);
    }

    /// <summary>
    /// 页面入场动画：淡入 + 轻微上浮，观感参考 Microsoft Store 的页面切换。
    /// 动画放在隐式显示（Opacity 0→1）上，不改变布局尺寸，
    /// 因此不会让内部控件因为测量变化而重排。
    /// </summary>
    private static void PlayPageEntrance(UIElement? page)
    {
        if (page is null) return;

        page.Opacity = 0;

        var transform = new TranslateTransform { Y = 12 };
        page.RenderTransform = transform;

        var fade = new DoubleAnimation
        {
            From = 0, To = 1,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        var slide = new DoubleAnimation
        {
            From = 12, To = 0,
            Duration = TimeSpan.FromMilliseconds(280),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        Storyboard.SetTarget(fade, page);
        Storyboard.SetTargetProperty(fade, "Opacity");
        Storyboard.SetTarget(slide, transform);
        Storyboard.SetTargetProperty(slide, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        storyboard.Begin();
    }

    private void UpdateNavSelection(string tag)
    {
        // NavigationView 的父项与子项都可能有相同 Tag，做一次规范化
        foreach (var item in Nav.MenuItems.OfType<NavigationViewItem>())
            if (item.Tag as string == tag) { Nav.SelectedItem = item; return; }

        foreach (var item in Nav.FooterMenuItems.OfType<NavigationViewItem>())
            if (item.Tag as string == tag) { Nav.SelectedItem = item; return; }
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            Navigate(tag);
    }

    public void SetStatus(string text)
    {
        if (DispatcherQueue is null) return;
        DispatcherQueue.TryEnqueue(() => TitleBarStatus.Text = text);
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        // async void 在第一个 await 处就返回，窗口随后立刻销毁，
        // 退房清理（停内核、移除转发规则）往往来不及跑完，
        // 残留进程会占着虚拟网卡，下次联机直接失败。
        //
        // 改成同步等待，但必须有上限：万一 LeaveAsync 卡住，
        // 不能让用户点关闭之后窗口关不掉。
        try
        {
            var leave = LLCL.Core.Link.LinkService.Instance.LeaveAsync();

            if (!leave.Wait(TimeSpan.FromSeconds(3)))
                LLCL.Core.Logger.Warn("关闭窗口时退出房间超时，继续关闭");
        }
        catch (Exception ex)
        {
            LLCL.Core.Logger.Warn($"关闭窗口时退出房间失败: {ex.Message}");
        }
    }
}










