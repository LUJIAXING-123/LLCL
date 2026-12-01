using System.Collections.ObjectModel;
using LLCL.Core;
using LLCL.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LLCL.Pages;

/// <summary>列表里的一个模组条目，把 <see cref="ModEntry"/> 映射成可绑定字段。</summary>
public sealed class ModItem
{
    public ModEntry Entry { get; init; } = new();

    public string DisplayName => Entry.DisplayName;

    public string DisplaySubtitle => Entry.DisplaySubtitle;

    public bool IsEnabled => Entry.IsEnabled;

    public string Initial =>
        string.IsNullOrEmpty(DisplayName) ? "?" : DisplayName[..1];

    public string StatusText
    {
        get
        {
            var size = Entry.SizeBytes switch
            {
                >= 1024 * 1024 => $"{Entry.SizeBytes / 1024.0 / 1024.0:F1} MB",
                >= 1024 => $"{Entry.SizeBytes / 1024.0:F0} KB",
                _ => $"{Entry.SizeBytes} B"
            };

            var state = Entry.IsEnabled ? "已启用" : "已禁用";
            var source = string.IsNullOrWhiteSpace(Entry.Source) ? "来源未知" : $"{Entry.Source} 安装";

            return $"{state} · {size} · {source} · {Entry.FileName}";
        }
    }

    public BitmapImage? IconSource
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Entry.IconPath) || !File.Exists(Entry.IconPath))
                return null;

            try
            {
                return new BitmapImage(new Uri(Entry.IconPath));
            }
            catch
            {
                return null;
            }
        }
    }

    public Visibility IconVisibility =>
        IconSource is null ? Visibility.Collapsed : Visibility.Visible;

    public Visibility IconPlaceholderVisibility =>
        IconSource is null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility DetailVisibility =>
        string.IsNullOrWhiteSpace(Entry.ProjectId) ? Visibility.Collapsed : Visibility.Visible;
}

/// <summary>
/// 版本设置里的「模组」分区：列出该实例 mods 目录下的 jar，支持启禁用、删除、跳转来源。
/// <para>
/// 做成面板而不是独立页面，是因为它天然属于某一个版本实例——
/// 单独放个入口还要再选一次版本，多此一举。
/// </para>
/// </summary>
public sealed partial class ModsPanel : UserControl
{
    private readonly ObservableCollection<ModItem> _items = [];
    private List<ModEntry> _all = [];
    private readonly string _versionId;
    private bool _loading;

    /// <summary>XAML 解析完成、所有控件可用后才为 true。事件处理里先判它。</summary>
    private bool _ready;

    public ModsPanel(string versionId)
    {
        _versionId = versionId;

        InitializeComponent();
        ModList.ItemsSource = _items;

        // ComboBoxItem 的 IsSelected="True" 会在 InitializeComponent 期间就触发
        // SelectionChanged，那时 SearchBox 还没创建，直接访问会 NRE。
        _ready = true;

        Loaded += (_, _) => _ = LoadAsync();
    }

    #region 加载

    private async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        LoadingRing.IsActive = true;

        try
        {
            var versionId = _versionId;

            // 读 jar 元数据要解压，必须离开 UI 线程
            _all = await Task.Run(() => ModScanner.Scan(versionId));

            ApplyFilter();
            UpdateSummary();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "加载模组列表失败");
            ShowEmpty("读取模组列表失败：" + ex.Message);
            SummaryText.Text = "读取失败";
        }
        finally
        {
            LoadingRing.IsActive = false;
            _loading = false;
        }
    }

    private void UpdateSummary()
    {
        var enabled = _all.Count(m => m.IsEnabled);
        var disabled = _all.Count - enabled;

        SummaryText.Text = _all.Count == 0
            ? "这个实例还没有安装任何模组。"
            : $"共 {_all.Count} 个模组：已启用 {enabled} 个，已禁用 {disabled} 个。";
    }

    private void ApplyFilter()
    {
        if (!_ready || SearchBox is null || FilterCombo is null) return;

        var keyword = SearchBox.Text?.Trim() ?? string.Empty;
        var filter = (FilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";

        IEnumerable<ModEntry> query = _all;

        query = filter switch
        {
            "enabled" => query.Where(m => m.IsEnabled),
            "disabled" => query.Where(m => !m.IsEnabled),
            _ => query
        };

        if (keyword.Length > 0)
        {
            query = query.Where(m =>
                m.DisplayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                m.ChineseName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                m.ModId.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        _items.Clear();
        foreach (var entry in query) _items.Add(new ModItem { Entry = entry });

        if (_items.Count == 0)
        {
            ShowEmpty(_all.Count == 0
                ? "可以在「下载」页安装模组，或直接把 jar 放进 mods 目录后点刷新。"
                : "没有匹配的模组，换个关键词试试。");
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            ModList.Visibility = Visibility.Visible;
        }
    }

    private void ShowEmpty(string message)
    {
        ModList.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = Visibility.Visible;
        EmptyDetail.Text = message;
    }

    #endregion

    #region 交互

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyFilter();

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var gameDir = VersionSettings.Load(_versionId).GetGameDir(_versionId);
            var modsDir = Path.Combine(gameDir, "mods");

            // 目录不存在时先建，否则资源管理器会报「找不到路径」
            Directory.CreateDirectory(modsDir);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = modsDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Logger.Warn($"打开 mods 目录失败: {ex.Message}");
        }
    }

    private async void ModToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { DataContext: ModItem item } toggle) return;

        var wantEnabled = toggle.IsOn;
        if (wantEnabled == item.Entry.IsEnabled) return;

        var ok = ModScanner.SetEnabled(item.Entry, wantEnabled);

        if (!ok)
        {
            // 文件被占用或目标已存在：把开关拨回去，别让界面说谎
            toggle.IsOn = item.Entry.IsEnabled;
            await ShowMessageAsync("切换失败", "无法修改该模组的文件名，可能正被游戏或其他程序占用。");
            return;
        }

        // 改的是文件名，重新扫一遍才能拿到新路径与状态
        LoadingRing.IsActive = true;
        try
        {
            _all = await Task.Run(() => ModScanner.Scan(_versionId));
            ApplyFilter();
            UpdateSummary();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModItem item }) return;

        var dialog = new ContentDialog
        {
            Title = "删除模组",
            Content = $"确定删除「{item.DisplayName}」吗？\n\n文件：{item.Entry.FileName}\n此操作不可撤销。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        if (!ModScanner.Delete(item.Entry, _versionId))
        {
            await ShowMessageAsync("删除失败", "文件可能正被占用，请关闭游戏后重试。");
            return;
        }

        LoadingRing.IsActive = true;
        try
        {
            _all = await Task.Run(() => ModScanner.Scan(_versionId));
            ApplyFilter();
            UpdateSummary();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void Detail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ModItem item }) return;

        var projectId = item.Entry.ProjectId;
        if (string.IsNullOrWhiteSpace(projectId)) return;

        var url = string.Equals(item.Entry.Source, "CurseForge", StringComparison.OrdinalIgnoreCase)
            ? $"https://www.curseforge.com/minecraft/mc-mods/project/{projectId}"
            : $"https://modrinth.com/mod/{projectId}";

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Logger.Warn($"打开模组页面失败 {url}: {ex.Message}");
        }
    }

    private async Task ShowMessageAsync(string title, string content)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = "知道了",
            XamlRoot = XamlRoot
        };

        await dialog.ShowAsync();
    }

    #endregion
}
