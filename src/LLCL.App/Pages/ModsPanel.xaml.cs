using System.Collections.ObjectModel;
using LLCL.Core;
using LLCL.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LLCL.Pages;

/// <summary>列表里的一个模组条目，把 <see cref="ModEntry"/> 映射成可绑定字段。</summary>
public sealed class ModItem : System.ComponentModel.INotifyPropertyChanged
{
    public ModEntry Entry { get; init; } = new();

    private bool _isSelected;

    /// <summary>批量操作用的勾选状态。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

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

        // 重新筛选后旧的勾选已经不在列表里了，按钮状态要跟着复位，
        // 否则会出现「列表里一个没选，但『启用所选』还能点」。
        SelectAllBox.IsChecked = false;
        UpdateSelectionState();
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

    #region 批量操作

    private void RowCheck_Changed(object sender, RoutedEventArgs e) => UpdateSelectionState();

    private void SelectAll_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;

        var select = SelectAllBox.IsChecked == true;

        // 只作用于当前筛选结果：用户筛出「已禁用」再全选，
        // 不该把已经启用的也勾上
        foreach (var item in _items) item.IsSelected = select;

        UpdateSelectionState();
    }

    private void UpdateSelectionState()
    {
        var selected = _items.Count(i => i.IsSelected);

        EnableSelectedButton.IsEnabled = selected > 0;
        DisableSelectedButton.IsEnabled = selected > 0;

        SelectionText.Text = selected == 0 ? string.Empty : $"已选 {selected} 个";
    }

    private async void EnableSelected_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyBatchAsync(true); }
        catch (Exception ex)
        {
            // async void 里漏出去的异常会直接打崩整个 App，
            // 而模组页是公测用户点得最多的地方，必须兜住。
            Logger.Error(ex, "批量启用模组失败");
            await ShowMessageAsync("操作失败", ex.Message);
        }
    }

    private async void DisableSelected_Click(object sender, RoutedEventArgs e)
    {
        try { await ApplyBatchAsync(false); }
        catch (Exception ex)
        {
            Logger.Error(ex, "批量禁用模组失败");
            await ShowMessageAsync("操作失败", ex.Message);
        }
    }

    private async Task ApplyBatchAsync(bool enabled)
    {
        var selected = _items.Where(i => i.IsSelected).Select(i => i.Entry).ToList();
        if (selected.Count == 0) return;

        // 已经是目标状态的不必动，避免无谓的文件改名
        var targets = selected.Where(m => m.IsEnabled != enabled).ToList();

        if (targets.Count == 0)
        {
            await ShowMessageAsync("没有需要修改的",
                $"选中的 {selected.Count} 个模组已经是「{(enabled ? "启用" : "禁用")}」状态。");
            return;
        }

        LoadingRing.IsActive = true;
        try
        {
            var (ok, failed) = ModScanner.SetEnabledMany(targets, enabled);

            _all = await Task.Run(() => ModScanner.Scan(_versionId));
            ApplyFilter();
            UpdateSummary();
            UpdateSelectionState();

            if (failed > 0)
            {
                await ShowMessageAsync("部分未成功",
                    $"已{(enabled ? "启用" : "禁用")} {ok} 个，{failed} 个失败。\n\n" +
                    "失败通常是文件正被游戏或其他程序占用，关闭后重试即可。");
            }
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    #endregion

    #region 检查更新

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_all.Count == 0) return;

        var tracked = _all.Count(m => !string.IsNullOrWhiteSpace(m.ProjectId));
        if (tracked == 0)
        {
            await ShowMessageAsync("无法检查更新",
                "这个实例里的模组都没有记录来源（不是通过启动器安装的）。\n\n" +
                "没有项目 ID 就无法查询平台，硬猜会给出错误的更新建议。\n" +
                "用「下载」页重新安装即可开始记录来源。");
            return;
        }

        CheckUpdatesButton.IsEnabled = false;
        LoadingRing.IsActive = true;

        List<ModUpdateInfo> report;
        try
        {
            var progress = new Progress<(string step, double ratio)>(p =>
            {
                SummaryText.Text = p.ratio >= 0
                    ? $"{p.step}…（{p.ratio:P0}）"
                    : $"{p.step}…";
            });

            report = await ModUpdateService.CheckAsync(_versionId, _all, progress);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "检查模组更新失败");
            await ShowMessageAsync("检查失败", ex.Message);
            return;
        }
        finally
        {
            LoadingRing.IsActive = false;
            CheckUpdatesButton.IsEnabled = true;
            UpdateSummary();
        }

        var updates = report.Where(r => r.HasUpdate).ToList();

        if (updates.Count == 0)
        {
            var skipped = report.Count(r => r.LatestFile is null);
            await ShowMessageAsync("已是最新",
                skipped > 0
                    ? $"检查了 {report.Count} 个模组，没有可用更新。\n其中 {skipped} 个在平台上找不到适配当前版本的构建。"
                    : $"检查了 {report.Count} 个模组，都是最新版本。");
            return;
        }

        await ShowUpdateDialogAsync(updates);
    }

    private async Task ShowUpdateDialogAsync(List<ModUpdateInfo> updates)
    {
        var checks = updates.Select(u => new ModUpdateChoice
        {
            Info = u,
            IsSelected = true,
            Text = $"{u.Mod.DisplayName}：{u.StatusText}"
        }).ToList();

        var list = new ListView
        {
            ItemsSource = checks,
            SelectionMode = ListViewSelectionMode.None,
            MaxHeight = 360
        };

        // 模板放在 XAML 资源里，不用运行时 XamlReader.Load——
        // 运行时解析失败只会抛一个没上下文的 XamlParseException，很难查。
        list.ItemTemplate = (DataTemplate)Resources["UpdateChoiceTemplate"];

        var dialog = new ContentDialog
        {
            Title = $"发现 {updates.Count} 个模组可更新",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "取消勾选可跳过某个模组。更新会下载新文件并删除旧文件。",
                        FontSize = 12,
                        TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current
                            .Resources["TextFillColorSecondaryBrush"]
                    },
                    list
                }
            },
            PrimaryButtonText = "更新所选",
            CloseButtonText = "取消",
            // 默认按钮放在「取消」：批量更新会删旧文件，
            // 不该因为用户顺手按了个回车就整批执行。
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var chosen = checks.Where(c => c.IsSelected).Select(c => c.Info).ToList();
        if (chosen.Count == 0) return;

        await ApplyUpdatesAsync(chosen);
    }

    private async Task ApplyUpdatesAsync(List<ModUpdateInfo> chosen)
    {
        LoadingRing.IsActive = true;
        var ok = 0;
        var failed = new List<string>();

        try
        {
            for (var i = 0; i < chosen.Count; i++)
            {
                var item = chosen[i];
                var latest = item.LatestFile;
                if (latest is null) continue;

                var index = i;
                var progress = new Progress<(string step, double ratio)>(p =>
                    SummaryText.Text = p.ratio >= 0
                        ? $"更新 {item.Mod.DisplayName}（{index + 1}/{chosen.Count}）{p.ratio:P0}"
                        : $"更新 {item.Mod.DisplayName}…");

                try
                {
                    await ModScanner.ApplyUpdateAsync(_versionId, item.Mod, latest, progress);
                    ok++;
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"更新模组失败 {item.Mod.FileName}");
                    failed.Add($"{item.Mod.DisplayName}：{ex.Message}");
                }
            }

            _all = await Task.Run(() => ModScanner.Scan(_versionId));
            ApplyFilter();
            UpdateSummary();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }

        if (failed.Count == 0)
        {
            await ShowMessageAsync("更新完成", $"已更新 {ok} 个模组。");
        }
        else
        {
            await ShowMessageAsync("部分更新失败",
                $"成功 {ok} 个，失败 {failed.Count} 个：\n\n" + string.Join("\n", failed.Take(5)));
        }
    }


    #endregion

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        // LoadAsync 内部已有 try/catch，这里再包一层：
        // 未来若在 LoadAsync 之外加了逻辑，不至于直接崩 App。
        try { await LoadAsync(); }
        catch (Exception ex)
        {
            Logger.Error(ex, "刷新模组列表失败");
            await ShowMessageAsync("刷新失败", ex.Message);
        }
    }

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
        catch (Exception ex)
        {
            Logger.Error(ex, "切换模组状态后刷新失败");
            await ShowMessageAsync("刷新失败", ex.Message);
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
        catch (Exception ex)
        {
            Logger.Error(ex, "删除模组后刷新失败");
            await ShowMessageAsync("刷新失败", ex.Message);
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

/// <summary>
/// 更新对话框里的一行。
/// 用普通类 + INotifyPropertyChanged 而不是 record：
/// 勾选状态要能双向绑回，record 没有通知。
/// </summary>
public sealed class ModUpdateChoice : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isSelected;

    public ModUpdateInfo Info { get; init; } = new();

    public string Text { get; init; } = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this,
                new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}




