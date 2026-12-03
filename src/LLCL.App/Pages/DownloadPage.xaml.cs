using System.Collections.ObjectModel;
using System.Diagnostics;
using LLCL.Core;
using LLCL.Core.Minecraft;
using LLCL.Core.Net;
using LLCL.Core.Resources;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLCL.Pages;

/// <summary>
/// 下载中心：左侧统一分类导航（原版 / 加载器 / 模组 / 整合包 / 资源包 / 光影 / 任务），
/// 右侧为对应内容，底部为操作区。
/// </summary>
public sealed partial class DownloadPage : Page
{
    private readonly ObservableCollection<VersionItem> _versions = new();
    private readonly ObservableCollection<ResourceCard> _resources = new();
    private readonly ObservableCollection<TaskCard> _tasks = new();

    private VersionManifest? _manifest;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _loaded;

    private string _section = "vanilla";
    private string? _selectedVersion;
    private ResourceHit? _selectedResource;
    private List<ResourceFile> _resourceFiles = [];

    public DownloadPage()
    {
        InitializeComponent();
        VersionList.ItemsSource = _versions;
        ResourceList.ItemsSource = _resources;
        TaskList.ItemsSource = _tasks;

        // 来源选择：默认全部，合并两个源一起展示
        ResourceSourceCombo.Items.Add("全部");
        ResourceSourceCombo.Items.Add("Modrinth");
        ResourceSourceCombo.Items.Add("CurseForge");
        ResourceSourceCombo.SelectedIndex = 0;
        ResourceSourceCombo.SelectionChanged += (_, _) =>
        {
            if (_loaded) _ = SearchResourcesAsync();
        };

        InitResourceFilters();

        // 默认选中项：原版页看正式版，加载器页默认 Fabric + 正式版。
        // 放在代码里设置，避免 XAML 里每个 RadioButton 都要写一遍 IsChecked。
        if (RadioRelease.IsChecked != true) RadioRelease.IsChecked = true;
        if (LoaderFabric.IsChecked != true) LoaderFabric.IsChecked = true;
        if (LoaderTypeRelease.IsChecked != true) LoaderTypeRelease.IsChecked = true;

        DownloadQueue.Changed += OnQueueChanged;
        VersionManager.VersionsChanged += OnVersionsChanged;
        DownloadQueue.ProgressUpdated += OnQueueProgress;

        Loaded += (_, _) =>
        {
            // 每次回到本页都恢复真实下载状态，避免界面与队列脱节
            RefreshTasks();

            if (_loaded) return;
            _loaded = true;
            GameNav.SelectedIndex = 0;
            _ = LoadAsync();
        };
    }

    #region 初始化

    private async Task LoadAsync()
    {
        try
        {
            _manifest = await VersionManifestService.GetManifestAsync(true);
            FilterVersions();
            PopulateMcVersions();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "获取版本清单失败");
            SelectedText.Text = "版本清单获取失败：" + ex.Message;
        }
    }

    private void PopulateMcVersions()
    {
        if (_manifest is null) return;

        var current = SelectedMcVersion();

        // 左列：可安装的游戏版本
        var items = _manifest.Versions
            .Where(v => v.Type == "release")
            .Take(120)
            .Select(v => new VersionItem
            {
                Id = v.Id,
                TypeDisplay = "正式版",
                ReleaseDate = FormatReleaseDate(v.ReleaseTime)
            })
            .ToList();

        McVersionList.ItemsSource = items;

        if (!string.IsNullOrEmpty(current))
        {
            var match = items.FirstOrDefault(i => i.Id == current);
            if (match is not null) McVersionList.SelectedItem = match;
        }

        if (McVersionList.SelectedItem is null && items.Count > 0)
            McVersionList.SelectedIndex = 0;

        PopulateDetailGameVersions();

        // 游戏版本就绪后，若当前就在加载器页，立即查询并自动选中加载器版本
        if (_section == "loader") _ = LoadLoaderVersionsAsync();

        // 后台预热四种加载器版本，切过去时无需等待网络
        var defaultMc = SelectedMcVersion();
        if (!string.IsNullOrEmpty(defaultMc)) PrefetchLoaders(defaultMc);

        // 后台预热社区资源首页，切到模组/整合包等分类时立即出结果
        PrefetchResources();
    }

    /// <summary>当前选中的游戏版本（加载器页左列）。</summary>
    private string? SelectedMcVersion()
        => (McVersionList?.SelectedItem as VersionItem)?.Id;

    /// <summary>版本清单里的发布时间是字符串，这里只取日期部分，解析失败就不显示。</summary>
    private static string FormatReleaseDate(string? raw)
        => DateTime.TryParse(raw, out var time)
            ? time.ToLocalTime().ToString("yyyy-MM-dd")
            : string.Empty;

    /// <summary>
    /// 填充二级页面的游戏版本下拉框。
    /// 数据来自版本清单，只列出正式版，避免列表过长。
    /// </summary>
    private void PopulateDetailGameVersions()
    {
        if (_manifest is null) return;

        DetailGameVersionCombo.Items.Clear();

        // 列表页已经选过游戏版本 / 加载器时，把选中的值放到最前面并默认选中，
        // 这样从列表点进详情不用再重选一次。
        var preferredVersion = _resourceGameVersion;
        var preferredLoader = _resourceLoader;

        DetailGameVersionCombo.Items.Add("全部版本");
        if (!string.IsNullOrWhiteSpace(preferredVersion) &&
            DetailGameVersionCombo.Items.Contains(preferredVersion) == false)
        {
            DetailGameVersionCombo.Items.Add(preferredVersion);
        }

        foreach (var version in _manifest.Versions.Where(v => v.Type == "release").Take(120))
        {
            if (version.Id == preferredVersion) continue;
            DetailGameVersionCombo.Items.Add(version.Id);
        }

        DetailGameVersionCombo.SelectedIndex =
            string.IsNullOrWhiteSpace(preferredVersion) ? 0
            : DetailGameVersionCombo.Items.IndexOf(preferredVersion) is var i && i >= 0 ? i : 0;

        // 加载器同理：优先选中列表页筛的那个
        if (DetailLoaderCombo.ItemsSource is IEnumerable<string> options)
        {
            var list = options.ToList();
            var index = string.IsNullOrWhiteSpace(preferredLoader)
                ? 0
                : list.FindIndex(o => string.Equals(o, preferredLoader, StringComparison.OrdinalIgnoreCase));

            DetailLoaderCombo.SelectedIndex = index >= 0 ? index : 0;
        }
    }

    private void ResourceVersion_Changed(object sender, SelectionChangedEventArgs e)
    {
        // 版本筛选已移到二级页面，这里保留空实现以免事件签名失配
    }

    /// <summary>二级页面的游戏版本筛选。</summary>
    private void DetailGameVersion_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PanelResourceDetail.Visibility == Visibility.Visible) _ = LoadDetailFilesAsync();
    }

    /// <summary>
    /// 预热社区资源的分类首页。
    /// <para>
    /// 资源搜索要同时请求 Modrinth 与 CurseForge，首次进入往往要等好几秒。
    /// 这里在后台提前取好四类结果的首屏并缓存，用户切过去时直接命中缓存。
    /// 缓存带过期时间，避免显示过时数据。
    /// </para>
    /// </summary>
    private void PrefetchResources()
    {
        var types = new[]
        {
            ResourceType.Mod, ResourceType.Modpack,
            ResourceType.ResourcePack, ResourceType.Shader
        };

        foreach (var type in types)
        {
            if (_resourceCache.TryGetValue(type, out var cached) &&
                !cached.IsExpired) continue;

            _ = Task.Run(async () =>
            {
                try
                {
                    var hits = await ResourceService.SearchModrinthAsync(string.Empty, type,
                        limit: ResourcePageSize, offset: 0);
                    var cf = await ResourceService.SearchCurseForgeAsync(string.Empty, type,
                        limit: ResourcePageSize, offset: 0);

                    // 必须与 FetchResourceBatchAsync 使用同一套合并算法，
                    // 否则缓存命中时排序规则会与实时查询不一致。
                    var merged = MergeByScore(hits, cf, type, null);

                    _resourceCache[type] = new ResourceCacheEntry
                    {
                        Hits = merged,
                        ExpireTick = Environment.TickCount64 + 10 * 60 * 1000
                    };

                    Logger.Info($"预热资源 {type}: {merged.Count} 条");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"预热资源 {type} 失败: {ex.Message}");
                }
            });
        }
    }

    /// <summary>资源首页缓存条目。</summary>
    private sealed class ResourceCacheEntry
    {
        public List<ResourceHit> Hits { get; init; } = [];

        /// <summary>
        /// 过期时刻，用 <see cref="Environment.TickCount64"/>（单调时钟）而不是 DateTime.Now。
        /// 用户手动改系统时间、或从休眠恢复导致时间回拨时，
        /// DateTime.Now 会倒退，「现在 &lt; 过期时刻」恒为真，缓存永远不过期——
        /// 表现是资源页一直显示几天前的列表。
        /// </summary>
        public long ExpireTick { get; init; }

        public bool IsExpired => Environment.TickCount64 > ExpireTick;
    }

    // 并发字典：预热任务在线程池写，界面线程同时读，普通 Dictionary 不安全
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ResourceType, ResourceCacheEntry> _resourceCache = new();

    #endregion

    /// <summary>按 Tag 切换到指定分类（会同步左侧导航的选中状态）。</summary>
    private void SelectSection(string tag)
    {
        foreach (var list in new[] { GameNav, ResourceNav, OtherNav })
        {
            foreach (var raw in list.Items)
            {
                if (raw is ListViewItem item && item.Tag is string t &&
                    string.Equals(t, tag, StringComparison.Ordinal))
                {
                    list.SelectedItem = item;
                    return;
                }
            }
        }
    }
    #region 分类导航

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListView list || list.SelectedItem is not ListViewItem item) return;
        if (item.Tag is not string tag) return;

        // 三组列表互斥选中
        foreach (var other in new[] { GameNav, ResourceNav, OtherNav })
            if (!ReferenceEquals(other, list)) other.SelectedItem = null;

        _section = tag;
        Logger.Debug($"[下载] 切换到分类 {tag}");
        ApplySection();
    }

    private void ApplySection()
    {
        // 切换到别的分类时销毁二级页面，避免下次进入残留上一次的资源
        if (PanelResourceDetail.Visibility == Visibility.Visible) CloseResourceDetail();

        PanelVanilla.Visibility = _section == "vanilla" ? Visibility.Visible : Visibility.Collapsed;
        PanelLoader.Visibility = _section == "loader" ? Visibility.Visible : Visibility.Collapsed;
        PanelTasks.Visibility = _section == "tasks" ? Visibility.Visible : Visibility.Collapsed;

        var isResource = _section is "mod" or "modpack" or "resourcepack" or "shader";
        PanelResource.Visibility = isResource ? Visibility.Visible : Visibility.Collapsed;

        if (isResource)
        {
            ResourceTitle.Text = _section switch
            {
                "mod" => "模组",
                "modpack" => "整合包",
                "resourcepack" => "资源包",
                _ => "光影"
            };
            PanelResource.Visibility = Visibility.Visible;

            UpdateResourceFilterVisibility();
            _ = SearchResourcesAsync();
        }

        if (_section == "loader") _ = LoadLoaderVersionsAsync();
        if (_section == "tasks") RefreshTasks();

        InstallButton.Visibility = _section == "tasks" ? Visibility.Collapsed : Visibility.Visible;
        DetailButton.Visibility = _section is "vanilla" ? Visibility.Visible : Visibility.Collapsed;

        if (_section == "tasks")
        {
            SelectedText.Text = "下载任务管理";
            InstallButton.IsEnabled = false;
            DetailButton.IsEnabled = false;
        }
        else
        {
            ResetSelection();
        }
    }

    private void ResetSelection()
    {
        _selectedVersion = null;
        _selectedResource = null;
        DetailButton.IsEnabled = false;

        SelectedText.Text = _section switch
        {
            "loader" => "选择游戏版本与加载器版本后点击下载",
            "mod" => "搜索并选择一个模组",
            "modpack" => "搜索并选择一个整合包",
            "resourcepack" => "搜索并选择一个资源包",
            "shader" => "搜索并选择一个光影",
            _ => "选择一个游戏版本"
        };

        UpdateInstallButtonState();
    }

    #endregion

    #region 原版

    /// <summary>
    /// 判断是否为愚人节版本。
    /// 官方清单不提供这个分类，只能按已知版本 ID 匹配；
    /// 这里覆盖历年常见条目，未收录的新版本可后续补充。
    /// </summary>
    private static bool IsAprilFools(string id) => id.ToLowerInvariant() switch
    {
        "2.0" or "15w14a" or "1.rv-pre1" or "3d shareware v1.34" => true,
        "20w14infinite" or "22w13oneblockatatime" => true,
        "23w13a_or_b" or "24w14potato" or "25w14craftmine" => true,
        _ => false
    };

    private void FilterVersions()
    {        if (_manifest is null) return;

        var query = SearchBox.Text?.Trim() ?? string.Empty;
        var types = new List<string>();
        if (RadioRelease.IsChecked == true) types.Add("release");
        else if (RadioSnapshot.IsChecked == true) types.Add("snapshot");
        else if (RadioOld.IsChecked == true) types.AddRange(["old_alpha", "old_beta"]);

        // 愚人节版本没有独立 type，靠版本 ID 识别。
        // 官方清单里它们多为快照，也有一部分被标成 old_beta，所以这里单独匹配。
        var aprilOnly = RadioApril.IsChecked == true;

        _versions.Clear();
        foreach (var version in _manifest.Versions)
        {
            if (aprilOnly)
            {
                if (!IsAprilFools(version.Id)) continue;
            }
            else
            {
                if (types.Count > 0 && !types.Contains(version.Type)) continue;
            }

            if (query.Length > 0 && !version.Id.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;

            _versions.Add(new VersionItem
            {
                Id = version.Id,
                TypeDisplay = version.Type switch
                {
                    "release" => "正式版",
                    "snapshot" => "快照",
                    "old_alpha" => "远古 Alpha",
                    "old_beta" => "远古 Beta",
                    _ => version.Type
                },
                ReleaseDate = version.ReleaseTime.Length >= 10 ? version.ReleaseTime[..10] : version.ReleaseTime,
                Url = version.Url
            });
        }
    }

    private void Type_Changed(object sender, RoutedEventArgs e) => FilterVersions();

    private void Search_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) FilterVersions();
    }

    private void VersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (VersionList.SelectedItem is not VersionItem item) return;
        _selectedVersion = item.Id;
        SelectedText.Text = $"将安装 {item.Id}";
        UpdateInstallButtonState();
        DetailButton.IsEnabled = Directory.Exists(Path.Combine(Paths.VersionsDir, item.Id));
    }

    private void VersionList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is VersionItem item) VersionList.SelectedItem = item;
    }

    private void Detail_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVersion is null) return;
        MainWindow.Instance?.ShowVersionSettings(_selectedVersion);
    }

    #endregion

    #region 加载器

    /// <summary>
    /// 加载器版本查询的请求序号。切换加载器类型或游戏版本都会自增，
    /// 迟到的旧响应据此丢弃——否则先发起的 Fabric 查询晚回来，
    /// 会把已经显示出来的 Forge 列表覆盖成 Fabric 的版本。
    /// </summary>
    private int _loaderSeq;

    private async Task LoadLoaderVersionsAsync()
    {
        var mc = SelectedMcVersion();

        // 游戏版本未就绪时不做查询；等 PopulateMcVersions 选好默认项后会再次调用
        if (string.IsNullOrEmpty(mc)) return;

        var kind = CurrentLoaderKind();
        var seq = ++_loaderSeq;

        // 已有缓存则立即使用，切换加载器标签时无需重新等网络
        if (_loaderCache.TryGetValue((kind, mc), out var cached))
        {
            ApplyLoaderVersions(cached, mc, kind, mc);
            return;
        }

        LoaderVersionList.ItemsSource = null;
        LoaderSummary.Text = $"正在查询 {CurrentLoaderName()} {mc} 的版本…";
        UpdateInstallButtonState();

        // 首次请求失败很常见（镜像偶发 5xx），重试一次再报错。
        Exception? last = null;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try
            {
                var versions = await LoaderInstaller.GetVersionsAsync(kind, mc);

                // 期间用户切了加载器或游戏版本，这次结果作废
                if (seq != _loaderSeq) return;

                if (versions.Count > 0 || attempt == 2)
                {
                    _loaderCache[(kind, mc)] = versions;
                    ApplyLoaderVersions(versions, mc, kind, mc);
                    return;
                }

                Logger.Info($"{CurrentLoaderName()} {mc} 返回空列表，重试一次");
            }
            catch (Exception ex)
            {
                last = ex;
                Logger.Warn($"查询加载器版本失败（第 {attempt} 次）: {ex.Message}");
            }

            if (seq != _loaderSeq) return;
        }

        if (seq != _loaderSeq) return;

        LoaderSummary.Text = "查询失败：" + LLCL.Core.Link.FriendlyError.ToText(last!);
        Logger.Error(last!, "查询加载器版本失败");
        UpdateInstallButtonState();
    }

    /// <summary>把查询结果填入右列列表并自动选中最新版本。</summary>
    private void ApplyLoaderVersions(List<LoaderVersionInfo> versions, string mc,
        LoaderInstaller.Kind kind, string kindMc)
    {
        // 双保险：即使被别处调用，也确认结果与当前选择一致
        if (kind != CurrentLoaderKind() ||
            !string.Equals(kindMc, SelectedMcVersion(), StringComparison.OrdinalIgnoreCase))
            return;

        var items = versions
            .Take(80)
            .Select((v, index) => new LoaderVersionItem
            {
                Version = v.Version,
                // 第一条是最新版本，标一下让用户知道可以直接装
                Note = index == 0 ? "最新" : string.Empty,
                TypeDisplay = v.Stable ? "稳定" : string.Empty
            })
            .ToList();

        LoaderVersionList.ItemsSource = items;

        // 自动选中最新版本，用户无需手动点选即可安装
        if (items.Count > 0) LoaderVersionList.SelectedIndex = 0;

        LoaderSummary.Text = versions.Count == 0
            ? $"未找到适用于 {mc} 的 {CurrentLoaderName()} 版本"
            : $"{CurrentLoaderName()} · {mc} · 共 {versions.Count} 个可用版本";
        InstallButton.IsEnabled = versions.Count > 0;
        UpdateLoaderNote(mc);
        UpdateInstallButtonState();
    }

    /// <summary>
    /// 后台预热四种加载器的版本列表。
    /// 用户切到「模组加载器」页时通常已经有结果，不再干等网络。
    /// </summary>
    private void PrefetchLoaders(string mc)
    {
        foreach (var kind in new[]
                 {
                     LoaderInstaller.Kind.Fabric, LoaderInstaller.Kind.Quilt,
                     LoaderInstaller.Kind.Forge, LoaderInstaller.Kind.NeoForge
                 })
        {
            var key = (kind, mc);
            if (_loaderCache.ContainsKey(key)) continue;

            _ = Task.Run(async () =>
            {
                try
                {
                    var versions = await LoaderInstaller.GetVersionsAsync(kind, mc);
                    _loaderCache[key] = versions;
                    Logger.Info($"预热 {kind} {mc}: {versions.Count} 个版本");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"预热 {kind} {mc} 失败: {ex.Message}");
                }
            });
        }
    }

    // 同上：预加载器版本在线程池写，界面线程读
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(LoaderInstaller.Kind, string), List<LoaderVersionInfo>> _loaderCache = new();

    private void UpdateLoaderNote(string mc)
    {
        var installed = Directory.Exists(Path.Combine(Paths.VersionsDir, mc));
        LoaderNote.Text = installed
            ? $"将基于已安装的 {mc} 安装加载器，完成后会生成一个新版本。"
            : $"尚未安装原版 {mc}：安装时会先自动下载原版，再安装加载器。";
    }

    private LoaderInstaller.Kind CurrentLoaderKind() =>
        LoaderForge.IsChecked == true ? LoaderInstaller.Kind.Forge
        : LoaderNeoForge.IsChecked == true ? LoaderInstaller.Kind.NeoForge
        : LoaderQuilt.IsChecked == true ? LoaderInstaller.Kind.Quilt
        : LoaderInstaller.Kind.Fabric;

    private string CurrentLoaderName() => CurrentLoaderKind() switch
    {
        LoaderInstaller.Kind.Forge => "Forge",
        LoaderInstaller.Kind.NeoForge => "NeoForge",
        LoaderInstaller.Kind.Quilt => "Quilt",
        _ => "Fabric"
    };

    private void Loader_Changed(object sender, RoutedEventArgs e) => _ = LoadLoaderVersionsAsync();

    /// <summary>左列换了游戏版本，重新查右列的加载器版本。</summary>
    private void McVersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded && _section == "loader") _ = LoadLoaderVersionsAsync();
    }

    /// <summary>右列选中具体加载器版本后，刷新说明与安装按钮文案。</summary>
    private void LoaderVersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedLoaderVersion() is not { Length: > 0 } version) return;

        var mc = SelectedMcVersion();
        if (string.IsNullOrEmpty(mc)) return;

        LoaderSummary.Text = $"{CurrentLoaderName()} {version} · {mc}";
    }

    /// <summary>当前选中的加载器版本（右列）。</summary>
    private string? SelectedLoaderVersion()
        => (LoaderVersionList?.SelectedItem as LoaderVersionItem)?.Version;

    private void LoaderSearch_Submitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        => ApplyLoaderSearch();

    private void LoaderSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        => ApplyLoaderSearch();

    private void LoaderType_Changed(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        ApplyLoaderSearch();
    }

    /// <summary>
    /// 搜索 / 筛选游戏版本（左列）。右列不动——
    /// 用户是在挑「给哪个版本装」，不是筛选加载器版本号。
    /// </summary>
    private void ApplyLoaderSearch()
    {
        if (_manifest is null) return;

        var keyword = LoaderSearchBox.Text?.Trim() ?? string.Empty;

        // 版本类型：默认只看正式版，可选快照或全部
        var includeAll = LoaderTypeAll.IsChecked == true;
        var includeSnapshot = LoaderTypeSnapshot.IsChecked == true;
        var includeRelease = LoaderTypeRelease.IsChecked == true || (!includeAll && !includeSnapshot);

        var items = _manifest.Versions
            .Where(v => includeAll ||
                        (includeRelease && v.Type == "release") ||
                        (includeSnapshot && v.Type == "snapshot"))
            .Where(v => keyword.Length == 0 ||
                        v.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            .Take(150)
            .Select(v => new VersionItem
            {
                Id = v.Id,
                TypeDisplay = v.Type switch
                {
                    "release" => "正式版",
                    "snapshot" => "快照",
                    _ => v.Type
                },
                ReleaseDate = FormatReleaseDate(v.ReleaseTime)
            })
            .ToList();

        McVersionList.ItemsSource = items;

        if (items.Count > 0)
        {
            McVersionList.SelectedIndex = 0;
        }
        else
        {
            LoaderVersionList.ItemsSource = null;
            LoaderSummary.Text = "没有匹配的游戏版本，换个关键词或筛选条件试试";
            InstallButton.IsEnabled = false;
        }
    }

    /// <summary>
    /// 删除已无作用的原版版本目录。
    /// <para>
    /// 删除前必须确认加载器版本确实自包含：
    /// 存在同名 jar、且版本 JSON 中不含 inheritsFrom。
    /// 任一条件不满足就保留原版，避免误删导致加载器版本无法启动。
    /// </para>
    /// </summary>
    private static void DeleteVanillaIfRedundant(string mcDir, string mcVersion, string loaderVersionId)
    {
        try
        {
            var loaderDir = Path.Combine(Paths.VersionsDir, loaderVersionId);
            var loaderJar = Path.Combine(loaderDir, loaderVersionId + ".jar");
            var loaderJson = Path.Combine(loaderDir, loaderVersionId + ".json");

            if (!File.Exists(loaderJar))
            {
                Logger.Warn($"加载器版本缺少 jar，保留原版 {mcVersion}");
                return;
            }

            if (!File.Exists(loaderJson))
            {
                Logger.Warn($"加载器版本缺少 JSON，保留原版 {mcVersion}");
                return;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(loaderJson));
            if (doc.RootElement.TryGetProperty("inheritsFrom", out _))
            {
                Logger.Warn($"加载器版本仍依赖 inheritsFrom，保留原版 {mcVersion}");
                return;
            }

            if (!Directory.Exists(mcDir)) return;

            Directory.Delete(mcDir, true);
            Logger.Info($"已删除冗余原版版本 {mcVersion}（{loaderVersionId} 已自包含）");
        }
        catch (Exception ex)
        {
            Logger.Warn($"删除原版版本 {mcVersion} 失败: {ex.Message}");
        }
    }
    private async void InstallLoader_Click(object sender, RoutedEventArgs e)
    {
        var mc = SelectedMcVersion();
        var loaderVersion = SelectedLoaderVersion();
        if (mc is null || loaderVersion is null || _busy) return;

        BeginBusy();
        var progress = MakeProgress();
        var cts = _cts;
        if (cts is null) { EndBusy(); return; }

        try
        {
            string newId = string.Empty;
            var loaderState = await DownloadQueue.RunAsync(
                $"安装 {CurrentLoaderName()} {loaderVersion}", DownloadTaskKind.Loader,
                async (_, token) =>
                {
                    // 原版未安装时先临时装一份，供加载器读取 jar 与 libraries；
                    // 加载器版本自包含后，这份原版即成为冗余，安装成功后清理。
                    var mcDir = Path.Combine(Paths.VersionsDir, mc);
                    var installedMc = Directory.Exists(mcDir);
                    var tempVanilla = false;

                    if (!installedMc)
                    {
                        SetStatus("正在下载原版游戏…");
                        await VanillaInstaller.InstallAsync(mc, Paths.VersionsDir, progress, token);
                        tempVanilla = true;
                    }

                    newId = await LoaderInstaller.InstallAsync(CurrentLoaderKind(), mc, loaderVersion,
                        progress, token);

                    // 仅当原版是本次临时安装、且加载器版本确认已自包含时才删除
                    if (tempVanilla)
                    {
                        SetStatus("清理临时原版…");
                        DeleteVanillaIfRedundant(mcDir, mc, newId);
                    }
                }, cts.Token, mc);

            // 取消不抛异常，只是返回 Canceled。不检查的话会在用户取消后
            // 仍然写出「✓ 安装完成」，还把半成品记成上次启动版本。
            if (loaderState == DownloadState.Canceled)
            {
                SetStatus("已取消安装");
                return;
            }

            SetStatus($"✓ {newId} 安装完成");
            SelectedText.Text = $"已安装 {newId}";
            _selectedVersion = newId;
            DetailButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消并清理临时文件");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"安装加载器失败 {mc} {loaderVersion}");
            SetStatus("安装失败：" + LLCL.Core.Link.FriendlyError.ToText(ex));
        }
        finally
        {
            EndBusy();
            RefreshTasks();
        }
    }

    #endregion

    #region 社区资源

    private ResourceType CurrentResourceType() => _section switch
    {
        "modpack" => ResourceType.Modpack,
        "resourcepack" => ResourceType.ResourcePack,
        "shader" => ResourceType.Shader,
        _ => ResourceType.Mod
    };

    private void ResourceSearch_Submitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        => _ = SearchResourcesAsync();

    private void ResourceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResourceList.SelectedItem is not ResourceCard card) return;

        _resourceFiles = [];
        _selectedResource = new ResourceHit
        {
            Id = card.Id,
            Name = card.Name,
            Source = card.Source == "Modrinth" ? ResourceSource.Modrinth : ResourceSource.CurseForge,
            Type = CurrentResourceType()
        };

        SelectedText.Text = $"已选择：{card.Name}";
        UpdateInstallButtonState();
    }

    private void ResourceList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ResourceCard card) OpenResourceDetail(card);
    }

    #region 资源二级页面

    /// <summary>二级页面当前打开的资源。</summary>
    private ResourceCard? _detailCard;

    /// <summary>二级页面拿到的全部可用文件。</summary>
    private List<ResourceFile> _detailFiles = [];

    /// <summary>用户在二级页面选中的具体版本。</summary>
    private ResourceFile? _detailFile;

    /// <summary>加载器选项。第一项表示不限制。</summary>
    private static readonly string[] LoaderOptions = ["不限", "fabric", "forge", "neoforge", "quilt"];

    /// <summary>
    /// 初始化资源列表页的版本 / 加载器筛选。
    /// 两个下拉框都用「全部」作为首项，其余按需填充。
    /// </summary>
    private void InitResourceFilters()
    {
        ResourceLoaderCombo.Items.Clear();
        ResourceLoaderCombo.Items.Add("全部");
        foreach (var loader in new[] { "fabric", "forge", "neoforge", "quilt" })
            ResourceLoaderCombo.Items.Add(loader);
        ResourceLoaderCombo.SelectedIndex = 0;

        ResourceGameVersionCombo.Items.Clear();
        ResourceGameVersionCombo.Items.Add("全部");

        // 已安装版本优先（取它们对应的原版版本号），其余给几个常见正式版兜底
        var installed = new List<string>();

        try
        {
            foreach (var entry in VersionManager.ScanAll())
            {
                var id = entry.Id;
                // 加载器版本的目录名形如 1.20.1-forge-47.4.22，取前面的原版号
                var dash = id.IndexOf("-forge-", StringComparison.OrdinalIgnoreCase);
                if (dash > 0) id = id[..dash];
                dash = id.IndexOf("-fabric", StringComparison.OrdinalIgnoreCase);
                if (dash > 0) id = id[..dash];
                dash = id.IndexOf("-neoforge", StringComparison.OrdinalIgnoreCase);
                if (dash > 0) id = id[..dash];
                dash = id.IndexOf("-quilt", StringComparison.OrdinalIgnoreCase);
                if (dash > 0) id = id[..dash];

                if (!string.IsNullOrWhiteSpace(id)) installed.Add(id);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取已安装版本用于筛选失败: {ex.Message}");
        }

        foreach (var id in installed
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderByDescending(v => v, Comparer<string>.Create(CompareVersion)))
        {
            ResourceGameVersionCombo.Items.Add(id);
        }

        ResourceGameVersionCombo.SelectedIndex = 0;
    }

    /// <summary>
    /// 加载器筛选只在模组与整合包下有意义，资源包 / 光影没有加载器概念。
    /// </summary>
    private void UpdateResourceFilterVisibility()
    {
        var supportsLoader = _section is "mod" or "modpack";

        ResourceLoaderCombo.Visibility = supportsLoader
            ? Visibility.Visible
            : Visibility.Collapsed;

        // 切走时把已选的加载器清掉，避免带着它去搜资源包
        if (!supportsLoader && ResourceLoaderCombo.SelectedIndex > 0)
            ResourceLoaderCombo.SelectedIndex = 0;
    }

    /// <summary>粗糙的版本比较，够用于排序下拉项。</summary>
    private static int CompareVersion(string? a, string? b)
    {
        static (int, int, int) Parse(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return (0, 0, 0);
            var parts = s.Split('.');
            return (Get(parts, 0), Get(parts, 1), Get(parts, 2));

            static int Get(string[] p, int i) =>
                i < p.Length && int.TryParse(p[i], out var n) ? n : 0;
        }

        var (a1, a2, a3) = Parse(a);
        var (b1, b2, b3) = Parse(b);

        var byMajor = a1.CompareTo(b1);
        if (byMajor != 0) return byMajor;
        var byMinor = a2.CompareTo(b2);
        return byMinor != 0 ? byMinor : a3.CompareTo(b3);
    }

    private void ResourceFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loaded) _ = SearchResourcesAsync();
    }

    private void OpenResourceDetail(ResourceCard card)
    {
        _detailCard = card;
        _detailFiles = [];
        _detailFile = null;

        DetailTitle.Text = card.Name;
        DetailSummary.Text = card.Summary;
        DetailVersionList.ItemsSource = null;
        DetailDependencyList.ItemsSource = null;
        DetailDependencySection.Visibility = Visibility.Collapsed;
        DetailSelectionText.Text = string.Empty;
        DetailStatus.Text = "正在读取可用版本…";

        // 只有模组与整合包需要区分加载器
        var needsLoader = _section is "mod" or "modpack";
        DetailLoaderCombo.Visibility = needsLoader ? Visibility.Visible : Visibility.Collapsed;
        if (needsLoader)
        {
            DetailLoaderCombo.ItemsSource = LoaderOptions;
            DetailLoaderCombo.SelectedIndex = 0;
        }

        // 游戏版本筛选：每次打开都重建并归位到「全部版本」
        PopulateDetailGameVersions();

        PanelResource.Visibility = Visibility.Collapsed;
        PanelResourceDetail.Visibility = Visibility.Visible;
        InstallButton.Visibility = Visibility.Collapsed;
        DetailButton.Visibility = Visibility.Collapsed;

        _ = LoadDetailFilesAsync();
    }

    /// <summary>
    /// 关闭详情页并清空其状态。
    /// 离开该界面时调用，避免下一次打开残留上次的资源与勾选。
    /// </summary>
    private void CloseResourceDetail()
    {
        PanelResourceDetail.Visibility = Visibility.Collapsed;

        _detailCard = null;
        _detailFiles = [];
        _detailFile = null;

        DetailVersionList.ItemsSource = null;
        DetailDependencyList.ItemsSource = null;
        DetailDependencySection.Visibility = Visibility.Collapsed;
        DetailSelectionText.Text = string.Empty;
        DetailStatus.Text = string.Empty;
        DetailProgress.Visibility = Visibility.Collapsed;
        DetailDownloadButton.IsEnabled = true;
    }

    /// <summary>
    /// 点击前置模组，打开对应平台的项目页。
    /// <para>
    /// 以前这里是勾选框，勾上就会连带下载。问题在于前置该用哪个版本、
    /// 是否与当前整合包兼容，启动器判断不可靠；让用户自己去页面看清再决定更稳妥。
    /// </para>
    /// </summary>
    private async void DetailDependency_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not DependencyItem dep) return;
        if (string.IsNullOrWhiteSpace(dep.ProjectId)) return;

        var isCurseForge = _detailCard?.Source == "CurseForge";
        var source = isCurseForge ? ResourceSource.CurseForge : ResourceSource.Modrinth;

        // 跳到启动器内的资源详情页，而不是把浏览器唤起。
        // 用户在启动器里点前置，本意是「看看这个前置要装哪个版本」，
        // 丢到网页反而要多一步复制粘贴，也看不到和当前实例的适配情况。
        try
        {
            // 先取项目信息，拿到名字、图标与简介，详情页才有内容可显示
            var name = await ResourceService.GetProjectNameAsync(source, dep.ProjectId);

            var card = new ResourceCard
            {
                Id = dep.ProjectId,
                Name = name ?? dep.ProjectId,
                Summary = dep.Label,
                Source = isCurseForge ? "CurseForge" : "Modrinth"
            };

            // 前置一定是模组：先切到模组分区再打开详情。
            // 顺序不能反——SelectSection 会触发 Nav_SelectionChanged → ApplySection，
            // 那一步会把详情页重置掉，先开详情会被立刻清空。
            SelectSection("mod");
            OpenResourceDetail(card);
        }
        catch (Exception ex)
        {
            Logger.Warn($"打开前置详情失败 {dep.ProjectId}: {ex.Message}");
            SetStatus("无法打开前置详情：" + ex.Message);
        }
    }

    private void DetailBack_Click(object sender, RoutedEventArgs e)
    {
        CloseResourceDetail();
        PanelResource.Visibility = Visibility.Visible;
        InstallButton.Visibility = _section == "tasks" ? Visibility.Collapsed : Visibility.Visible;
        DetailButton.Visibility = _section is "vanilla" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DetailLoader_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (PanelResourceDetail.Visibility == Visibility.Visible) _ = LoadDetailFilesAsync();
    }

    private async Task LoadDetailFilesAsync()
    {
        if (_detailCard is null) return;

        _detailFile = null;
        DetailSelectionText.Text = string.Empty;
        DetailDependencySection.Visibility = Visibility.Collapsed;
        DetailDependencyList.ItemsSource = null;
        DetailProgress.Visibility = Visibility.Visible;

        try
        {
            var loader = DetailLoaderCombo.SelectedItem as string;
            if (loader is "不限") loader = null;

            // 二级页面的游戏版本筛选
            var gameVersion = DetailGameVersionCombo.SelectedItem as string;
            if (gameVersion is "全部版本") gameVersion = null;

            var isCurseForge = _detailCard.Source == "CurseForge";

            _detailFiles = isCurseForge
                ? await ResourceService.GetCurseForgeFilesAsync(_detailCard.Id, gameVersion, loader)
                : await ResourceService.GetModrinthFilesAsync(_detailCard.Id, gameVersion, loader);

            // 按游戏版本分组：同一版本下的所有资源版本收进同一个折叠项
            var groups = new List<ResourceVersionGroup>();

            foreach (var group in _detailFiles
                         .GroupBy(f => FirstGameVersion(f.GameVersions))
                         .OrderByDescending(g => g.Key, GameVersionComparer.Instance))
            {
                var items = group.Select(f => new ResourceFileItem
                {
                    Name = string.IsNullOrEmpty(f.VersionName) ? f.FileName : f.VersionName,
                    Meta = string.Join(" · ", new[]
                    {
                        LLCL.Core.Net.DownloadTask.FormatSize(f.Size),
                        f.Loaders ?? string.Empty
                    }.Where(s => !string.IsNullOrEmpty(s))),
                    File = f
                }).ToList();

                groups.Add(new ResourceVersionGroup
                {
                    GameVersion = group.Key,
                    CountText = $"{items.Count} 个版本",
                    Items = items
                });
            }

            DetailVersionList.ItemsSource = groups;

            DetailStatus.Text = _detailFiles.Count == 0
                ? "该加载器下没有可用版本"
                : $"共 {groups.Count} 个游戏版本 · {_detailFiles.Count} 个文件";
        }
        catch (Exception ex)
        {
            DetailStatus.Text = "读取版本失败：" + LLCL.Core.Link.FriendlyError.ToText(ex);
            Logger.Error(ex, "读取资源版本失败");
        }
        finally
        {
            DetailProgress.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>取文件声明的第一个游戏版本，用于分组。</summary>
    private static string FirstGameVersion(string? gameVersions)
    {
        if (string.IsNullOrWhiteSpace(gameVersions)) return "未标注版本";
        return gameVersions.Split(',', StringSplitOptions.TrimEntries)[0];
    }

    /// <summary>按版本号语义比较，1.21.4 排在 1.21 之前。</summary>
    private sealed class GameVersionComparer : IComparer<string>
    {
        public static readonly GameVersionComparer Instance = new();

        public int Compare(string? x, string? y)
        {
            var a = Parse(x);
            var b = Parse(y);
            if (a is null || b is null) return string.CompareOrdinal(x, y);

            for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
            {
                var va = i < a.Count ? a[i] : 0;
                var vb = i < b.Count ? b[i] : 0;
                if (va != vb) return va.CompareTo(vb);
            }

            return 0;
        }

        private static List<int>? Parse(string? version)
        {
            if (string.IsNullOrWhiteSpace(version)) return null;

            var numbers = new List<int>();
            foreach (var part in version.Split('.', '-'))
            {
                if (!int.TryParse(part, out var value)) break;
                numbers.Add(value);
            }

            return numbers.Count == 0 ? null : numbers;
        }
    }

    /// <summary>点击某个具体版本即为选中，随后可直接下载。</summary>
    private async void DetailFile_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ResourceFileItem item) return;

        _detailFile = item.File;
        DetailSelectionText.Text = $"已选择：{item.Name}";

        DetailDependencyList.ItemsSource = null;
        DetailDependencySection.Visibility = Visibility.Collapsed;

        if (item.File.Dependencies.Count == 0) return;

        var isCurseForge = _detailCard?.Source == "CurseForge";
        var deps = new List<DependencyItem>();

        foreach (var dep in item.File.Dependencies.Take(8))
        {
            var name = await ResourceService.GetProjectNameAsync(
                isCurseForge ? ResourceSource.CurseForge : ResourceSource.Modrinth, dep.ProjectId);

            deps.Add(new DependencyItem
            {
                ProjectId = dep.ProjectId,
                Label = $"{(dep.IsRequired ? "必需" : "可选")} · {name ?? dep.ProjectId}",
                IsRequired = dep.IsRequired
            });
        }

        if (deps.Count == 0) return;

        DetailDependencyList.ItemsSource = deps;
        DetailDependencySection.Visibility = Visibility.Visible;
    }

    private async void DetailDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_detailCard is null)
        {
            DetailStatus.Text = "请先返回列表重新选择资源";
            return;
        }

        if (_detailFile is null)
        {
            DetailStatus.Text = "请先展开游戏版本并点选一个具体版本";
            return;
        }

        DetailDownloadButton.IsEnabled = false;
        DetailProgress.Visibility = Visibility.Visible;

        try
        {
            var type = CurrentResourceType();

            // 整合包不是「装进某个版本」的资源，而是一个独立的新实例，
            // 因此不走「安装到哪个版本」的弹窗，直接解压成一个新版本。
            if (type == ResourceType.Modpack)
            {
                await InstallModpackFromDetailAsync();
                return;
            }

            // 与列表页下载一致：弹出「安装到哪个版本」让用户选择
            var versionId = await PickTargetVersionAsync();
            if (versionId is null) return;

            var mainFile = _detailFile;
            var progress = MakeProgress();

            // 这里也要走 BeginBusy：切到「下载任务」页并拿到可取消的 token。
            // 之前用 default 传空 token，取消按钮对这条路径完全无效。
            // BeginBusy 内部会 CloseResourceDetail 清空 _detailCard / _detailFile，
            // 所以上面需要用的字段都已经取到局部变量里了。
            BeginBusy();
            var cts = _cts;
            if (cts is null) return;

            // 只下主文件。
            // 前置不再自动勾选安装：前置的版本与兼容性由整合包决定，
            // 启动器替用户挑版本并不可靠，误装会把错误版本的模组装进实例。
            // 需要前置时在详情页点开对应项目自行确认。
            var finalState = await DownloadQueue.RunAsync(
                $"下载 {mainFile.FileName}", DownloadTaskKind.Resource,
                async (_, token) =>
                {
                    await ResourceService.DownloadToVersionAsync(mainFile, versionId, type, progress, token);
                },
                cts.Token,
                versionId);

            if (finalState == DownloadState.Canceled)
            {
                DetailStatus.Text = "已取消下载";
                return;
            }

            DetailStatus.Text = $"已下载到版本「{versionId}」";
        }
        catch (OperationCanceledException)
        {
            // 取消是用户主动行为，不当作错误弹红字
            DetailStatus.Text = "已取消下载";
        }
        catch (Exception ex)
        {
            DetailStatus.Text = "下载失败：" + LLCL.Core.Link.FriendlyError.ToText(ex);
            Logger.Error(ex, "下载资源失败");
        }
        finally
        {
            EndBusy();
            DetailDownloadButton.IsEnabled = true;
            DetailProgress.Visibility = Visibility.Collapsed;
        }
    }

    private enum DuplicateChoice
    {
        Overwrite,
        NewCopy,
        Cancel
    }

    /// <summary>
    /// 找出已安装的同名整合包实例。
    /// 判断依据优先用实例里记录的整合包名（VersionSettings.DisplayName），
    /// 退而求其次看目录名，避免用户改过显示名后识别不到。
    /// </summary>
    private static string? FindExistingModpackInstance(string versionsRoot, string modpackName)
    {
        if (!Directory.Exists(versionsRoot)) return null;

        foreach (var dir in Directory.GetDirectories(versionsRoot))
        {
            var id = Path.GetFileName(dir);

            if (string.Equals(id, modpackName, StringComparison.CurrentCultureIgnoreCase))
                return id;

            try
            {
                var settings = LLCL.Core.Minecraft.VersionSettings.Load(id);
                if (!string.IsNullOrWhiteSpace(settings.DisplayName) &&
                    string.Equals(settings.DisplayName, modpackName, StringComparison.CurrentCultureIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(settings.ModpackSource))
                {
                    return id;
                }
            }
            catch
            {
                // 读不到设置就当没装过
            }
        }

        return null;
    }

    /// <summary>询问用户如何处理重复安装。</summary>
    private async Task<DuplicateChoice> AskDuplicateModpackAsync(string existingId, string modpackName)
    {
        var dialog = new ContentDialog
        {
            Title = "这个整合包已经装过了",
            Content = new TextBlock
            {
                Text = $"已存在实例「{existingId}」（{modpackName}）。\n\n" +
                       "覆盖安装会更新这个实例里的游戏与模组，保留你的存档与配置。\n" +
                       "新建副本会再占一份磁盘空间。",
                TextWrapping = TextWrapping.Wrap
            },
            PrimaryButtonText = "覆盖安装",
            SecondaryButtonText = "新建副本",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        return await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => DuplicateChoice.Overwrite,
            ContentDialogResult.Secondary => DuplicateChoice.NewCopy,
            _ => DuplicateChoice.Cancel
        };
    }

    /// <summary>
    /// 安装整合包：先下载压缩包，再解压成独立实例。
    /// 整合包自带完整的游戏与加载器信息，因此不需要用户先选一个已有版本。
    /// </summary>
    private async Task InstallModpackFromDetailAsync()
    {
        if (_detailCard is null || _detailFile is null) return;

        var file = _detailFile;

        // 实例名默认用整合包名称，去掉文件名不允许的字符
        var rawName = _detailCard.Name;
        var instanceId = new string(rawName
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c))
            .ToArray()).Trim();

        if (string.IsNullOrWhiteSpace(instanceId)) instanceId = "Modpack";

        var versionsRoot = Paths.VersionsDir;

        // 先看是否已经装过同一个整合包。
        // 之前只按目录名判重：目录已存在就无脑加 "-2"，
        // 结果重复安装会在磁盘上留下两份完整副本（实测各 670 MB）。
        // 现在按「实例里记录的整合包名」识别，并让用户自己决定怎么处理。
        var existing = FindExistingModpackInstance(versionsRoot, instanceId);

        if (existing is not null)
        {
            var choice = await AskDuplicateModpackAsync(existing, instanceId);
            if (choice == DuplicateChoice.Cancel) return;

            if (choice == DuplicateChoice.Overwrite)
            {
                // 覆盖安装：沿用原目录，不新建副本
                instanceId = existing;
            }
            else
            {
                // 新建副本：追加序号
                var copy = instanceId;
                var n = 2;
                while (Directory.Exists(Path.Combine(versionsRoot, copy)))
                {
                    copy = $"{instanceId}-{n}";
                    n++;
                }
                instanceId = copy;
            }
        }
        else
        {
            // 没有同名整合包，但目录名被别的版本占了，仍然要避让
            var candidate = instanceId;
            var suffix = 2;
            while (Directory.Exists(Path.Combine(versionsRoot, candidate)))
            {
                candidate = $"{instanceId}-{suffix}";
                suffix++;
            }
            instanceId = candidate;
        }

        var tempDir = Path.Combine(Paths.DataRoot, "Cache", "Modpack");
        Directory.CreateDirectory(tempDir);
        var archivePath = Path.Combine(tempDir, file.FileName);

        // 先把整合包名字取出来。
        // BeginBusy 会切到「下载任务」页，而 ApplySection 会调用 CloseResourceDetail()
        // 把 _detailCard / _detailFile 置空。之后如果再读 _detailCard 就是空引用，
        // 表现为点了下载之后流程直接中断（看起来既没跳转也没安装）。
        var modpackName = _detailCard.Name;

        // 必须走 BeginBusy：
        // 它会切到「下载任务」页、创建可取消的 _cts。
        // 之前这条路径直接调 RunAsync，导致点下载后页面不动，
        // 而且 _cts 为 null，取消按钮根本取消不了。
        BeginBusy();
        var progress = MakeProgress();
        var cts = _cts;
        if (cts is null) { EndBusy(); return; }

        try
        {
            // RunAsync 取消时不会抛异常，而是返回 Canceled。
            // 之前丢弃返回值无条件报成功，取消后界面仍显示「已安装」。
            var finalState = await DownloadQueue.RunAsync(
                $"安装整合包 {modpackName}", DownloadTaskKind.Resource,
                async (downloader, token) =>
                {
                    // 1. 下载整合包压缩包
                    progress?.Report(($"下载 {file.FileName}", 0.1));
                    await downloader.DownloadAllAsync(
                        [new LLCL.Core.Net.DownloadItem
                        {
                            Url = file.Url,
                            TargetPath = archivePath,
                            Sha1 = file.Sha1,
                            Size = file.Size
                        }], token);

                    // 2. 解压并安装
                    await ModpackInstaller.InstallAsync(archivePath, instanceId, versionsRoot, progress, token);

                    // 3. 清理临时压缩包
                    try { if (File.Exists(archivePath)) File.Delete(archivePath); } catch { }
                },
                cts.Token,
                instanceId);

            if (finalState == DownloadState.Canceled)
            {
                DetailStatus.Text = "已取消安装";
                return;
            }

            DetailStatus.Text = $"整合包已安装为版本「{instanceId}」，可在首页启动";
            _selectedVersion = instanceId;
        }
        catch (OperationCanceledException)
        {
            DetailStatus.Text = "已取消安装";
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "安装整合包失败");
            DetailStatus.Text = "安装失败：" + LLCL.Core.Link.FriendlyError.ToText(ex);
        }
        finally
        {
            EndBusy();

            // 无论成功还是取消，都把残留的半成品与临时压缩包清掉。
            // 之前取消后实例目录会留在 versions 下，看起来像装好了但启动不了。
            ModpackInstaller.CleanupArtifacts(instanceId, archivePath, versionsRoot);
        }
    }

    #endregion

    /// <summary>当前资源搜索的页码（从 1 开始）。</summary>
    private int _resourcePage = 1;

    /// <summary>上一次搜索使用的关键词与条件，供翻页时复用。</summary>
    private string _resourceQuery = string.Empty;
    private string? _resourceGameVersion;
    private string? _resourceLoader;
    private ResourceType _resourceType;

    /// <summary>
    /// 每个源单次请求的条数，取 40 与 PCL 的 RESULT_PAGE_SIZE 一致。
    /// 候选池越大，两个源混排得越均匀；若取 20，热门项目高度集中在
    /// 某一个源时容易整页都被该源占满。
    /// </summary>
    private const int ResourcePageSize = 40;


    /// <summary>记录本次搜索中哪个源没有返回结果，显示在状态文字里。</summary>
    private string? _sourceNote;

    /// <summary>
    /// 搜索请求序号。每次发起新搜索都会自增，
    /// 迟到的旧响应据此丢弃，避免切换分类后列表仍停留在上一次的结果。
    /// </summary>
    private int _searchSeq;

    private async Task SearchResourcesAsync()
    {
        // 注意：这里不能用 _busy 做拦截。
        // _busy 表示「当前有下载/安装在进行」，而切换资源分类与下载互不冲突；
        // 之前带上它会导致「下载资源后切到其它资源页，列表不刷新」。
        // 真正的防重入靠 _searchSeq 序号：新的搜索会让旧请求的结果被丢弃。
        if (!_loaded) return;
        if (ResourceSearchBox is null || ResourceList is null) return;

        var query = ResourceSearchBox.Text?.Trim() ?? string.Empty;

        // 列表页的版本 / 加载器筛选
        _resourceQuery = query;
        _resourceGameVersion = SelectedGameVersion();
        _resourceLoader = SelectedLoader();
        _resourceType = CurrentResourceType();

        await LoadResourcePageAsync(1, ++_searchSeq);
    }

    /// <summary>当前选中的游戏版本筛选，未选返回 null。</summary>
    private string? SelectedGameVersion()
    {
        var item = ResourceGameVersionCombo?.SelectedItem as string;
        return string.IsNullOrWhiteSpace(item) || item == "全部" ? null : item;
    }

    /// <summary>当前选中的加载器筛选，未选返回 null。</summary>
    private string? SelectedLoader()
    {
        var item = ResourceLoaderCombo?.SelectedItem as string;
        return string.IsNullOrWhiteSpace(item) || item == "全部" ? null : item;
    }

    /// <summary>
    /// 加载指定页并替换列表内容。分页模式而非追加上限，
    /// 因为两个源的搜索接口单次最多返回固定条数，
    /// 用页码翻页比「加载更多」更直观。
    /// </summary>
    private async Task LoadResourcePageAsync(int page, int seq = 0)
    {
        if (seq == 0) seq = ++_searchSeq;

        SelectedText.Text = $"正在加载第 {page} 页…";
        Dispatch(() => LoadMoreProgress.Visibility = Visibility.Visible);

        try
        {
            // 首页且无关键词时优先用预热缓存，避免重复请求
            List<ResourceHit>? cached = null;
            if (page == 1 &&
                string.IsNullOrWhiteSpace(_resourceQuery) &&
                (_resourceGameVersion is null) &&
                (ResourceSourceCombo?.SelectedIndex ?? 0) == 0 &&
                _resourceCache.TryGetValue(_resourceType, out var entry) &&
                !entry.IsExpired)
            {
                cached = entry.Hits;
            }

            var batch = cached ?? await FetchResourceBatchAsync((page - 1) * ResourcePageSize, default);

            // 期间用户又切了分类或翻了页，本次结果作废
            if (seq != _searchSeq) return;

            _resourcePage = page;
            _resources.Clear();

            var cards = batch.Select(ToCard).ToList();
            foreach (var card in cards) _resources.Add(card);

            // 中文简介逐条后台补齐，不阻塞列表显示
            _ = FillTranslationsAsync(cards);

            if (batch.Count == 0 && page > 1)
            {
                // 翻过头了，退回上一页
                _resourcePage = page - 1;
                SelectedText.Text = $"已经是最后一页（共 {page - 1} 页）";
            }
            else
            {
                SelectedText.Text = batch.Count == 0
                    ? "没有找到结果，试试其他关键词或切换类型"
                    : $"第 {page} 页 · 共 {_resources.Count} 个结果";
                if (!string.IsNullOrEmpty(_sourceNote)) SelectedText.Text += " · " + _sourceNote;
            }

            UpdatePageButtons();

            // 换分类 / 换筛选后回到顶部，否则新结果可能停在上一批的滚动位置
            if (page == 1)
            {
                try { ResourceList.ScrollIntoView(cards.FirstOrDefault()); } catch { }
            }

            Logger.Info($"[资源] {_resourceType} 第 {page} 页，{batch.Count} 条");
        }
        catch (Exception ex)
        {
            if (seq != _searchSeq) return;
            SelectedText.Text = "搜索失败：" + LLCL.Core.Link.FriendlyError.ToText(ex);
            Logger.Error(ex, "搜索社区资源失败");
        }
        finally
        {
            if (seq == _searchSeq)
            {
                Dispatch(() => LoadMoreProgress.Visibility = Visibility.Collapsed);
            }
        }
    }

    /// <summary>根据当前页与结果数量更新翻页按钮的可用状态。</summary>
    private void UpdatePageButtons()
    {
        if (PageText is null) return;

        PageText.Text = _resourcePage.ToString();

        var hasPrev = _resourcePage > 1;
        if (PrevPageButton is not null) PrevPageButton.IsEnabled = hasPrev;
        if (FirstPageButton is not null) FirstPageButton.IsEnabled = hasPrev;

        // 下一页：本页有结果就当作还有更多（服务端总数未知，按实际返回判断）
        var hasNext = _resources.Count > 0;
        if (NextPageButton is not null) NextPageButton.IsEnabled = hasNext;
    }

    private void FirstPage_Click(object sender, RoutedEventArgs e)
    {
        if (_resourcePage > 1) _ = LoadResourcePageAsync(1);
    }

    private void PrevPage_Click(object sender, RoutedEventArgs e)
    {
        if (_resourcePage > 1) _ = LoadResourcePageAsync(_resourcePage - 1);
    }

    private void NextPage_Click(object sender, RoutedEventArgs e)
    {
        _ = LoadResourcePageAsync(_resourcePage + 1);
    }

    /// <summary>
    /// 取一批结果。根据顶栏的来源选择决定查询方式：
    /// 全部 = 两个源并行合并，Modrinth / CurseForge = 只查对应源。
    /// </summary>
    private async Task<List<ResourceHit>> FetchResourceBatchAsync(int offset, CancellationToken ct)
    {
        var query = _resourceQuery;
        var gameVersion = _resourceGameVersion;
        var type = _resourceType;

        // 0=全部 1=Modrinth 2=CurseForge
        var sourceIndex = ResourceSourceCombo?.SelectedIndex ?? 0;

        var modrinth = new List<ResourceHit>();
        var curseforge = new List<ResourceHit>();
        var modrinthFailed = false;
        var curseforgeFailed = false;

        if (sourceIndex is 0 or 1)
        {
            try
            {
                modrinth = await ResourceService.SearchModrinthAsync(query, type, gameVersion,
                    _resourceLoader, limit: ResourcePageSize, offset: offset, ct: ct);
            }
            catch (Exception ex)
            {
                modrinthFailed = true;
                Logger.Warn($"Modrinth 搜索失败: {ex.Message}");
            }
        }

        if (sourceIndex is 0 or 2)
        {
            try
            {
                curseforge = await ResourceService.SearchCurseForgeAsync(query, type, gameVersion,
                    _resourceLoader, limit: ResourcePageSize, offset: offset, ct: ct);
            }
            catch (Exception ex)
            {
                curseforgeFailed = true;
                Logger.Warn($"CurseForge 搜索失败: {ex.Message}");
            }
        }

        // 加权评分后统一排序，见 MergeByScore 的说明
        var merged = MergeByScore(modrinth, curseforge, type, query);

        if (sourceIndex == 0)
        {
            _sourceNote = (modrinthFailed, curseforgeFailed) switch
            {
                (true, true) => "两个源都请求失败",
                (true, false) => "Modrinth 请求失败，当前仅显示 CurseForge",
                (false, true) => "CurseForge 请求失败，当前仅显示 Modrinth",
                _ => modrinth.Count == 0
                    ? "Modrinth 没有返回结果"
                    : curseforge.Count == 0
                        ? "CurseForge 没有返回结果"
                        : null
            };
        }
        else
        {
            _sourceNote = null;
        }

        return merged;
    }

    /// <summary>
    /// 合并两个源的结果并统一排序，逻辑照搬 PCL-CE 的 CompProjectsGet。
    /// <para>
    /// PCL-CE 分成两条路径，两者差异很大：
    /// </para>
    /// <para>
    /// <b>浏览（无关键词）</b>：直接用「下载量 × 源权重」比较，不取对数。
    /// 权重是按资源类型定的常数（Mod/整合包 Modrinth 记 7、CurseForge 记 1），
    /// 但只要不放进对数里，它就只是等比缩放，项目之间的相对次序依然由下载量决定。
    /// </para>
    /// <para>
    /// <b>搜索（有关键词）</b>：先算 log10 压缩量级，再叠加文本相似度。
    /// 这一步取对数是因为搜索场景下不同源的匹配度差异可能极大，
    /// 需要让相似度有足够权重。
    /// </para>
    /// <para>
    /// 之前的错误就是把搜索分支的对数公式用到了浏览分支：
    /// log(a×7) = log(a) + log(7)，权重退化成给整个源加一个常数分，
    /// 源与源之间被整体拉开，于是前 20 条全部来自同一个源。
    /// </para>
    /// </summary>
    private static List<ResourceHit> MergeByScore(List<ResourceHit> modrinth,
        List<ResourceHit> curseforge, ResourceType type, string? query)
    {
        // 照 PCL 的 ResourceSearcher.vb：先按平台分组（CurseForge 在前）再去重，
        // 顺序固定可避免两个请求返回顺序不同导致排名抖动。
        var ordered = new List<ResourceHit>(curseforge.Count + modrinth.Count);
        ordered.AddRange(curseforge);
        ordered.AddRange(modrinth);

        var all = new List<ResourceHit>(ordered.Count);

        foreach (var hit in ordered)
        {
            if (!all.Any(existing => IsSameProject(existing, hit, type)))
                all.Add(hit);
        }

        if (all.Count == 0) return all;

        // 源权重，取自 PCL 的 ResourceSearcher.vb（注意与 PCL-CE 不同）：
        //   Mod/整合包       CurseForge 1  / Modrinth 5
        //   数据包           CurseForge 10 / Modrinth 1
        //   资源包/光影      CurseForge 1  / Modrinth 4
        // PCL-CE 里的对应值是 7 与 5，这也是两边排名不同的根源。
        static double Weight(ResourceSource source, ResourceType type) => type switch
        {
            ResourceType.Mod or ResourceType.Modpack => source == ResourceSource.CurseForge ? 1 : 5,
            ResourceType.ResourcePack or ResourceType.Shader => source == ResourceSource.CurseForge ? 1 : 4,
            _ => source == ResourceSource.CurseForge ? 10 : 1
        };

        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var needle = query?.Trim() ?? string.Empty;

        var scored = new List<(ResourceHit Hit, double Score)>(all.Count);

        foreach (var hit in all)
        {
            var weighted = Math.Max(hit.Downloads, 1) * Weight(hit.Source, type);
            double score;

            if (hasQuery)
            {
                // 搜索：压缩量级后叠加匹配度
                score = Math.Log10(weighted) / 9 + MatchScore(hit, needle);
            }
            else
            {
                // 浏览：直接按加权下载量比较，不做对数变换
                score = weighted;
            }

            scored.Add((hit, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .Select(x => x.Hit)
            .ToList();
    }

    /// <summary>
    /// 判断两条结果是否指向同一个项目，逐条对应 PCL 的 ResourceProject.IsLike。
    /// <para>
    /// PCL 的判定是有序的短路径：任意一条不满足就直接判为不同项目，
    /// 只有全部通过才继续比对名称类字段。这样可以避免「名字相同但其实是两个项目」
    /// 造成的误删，例如 Sodium 在两个源都有真实条目。
    /// </para>
    /// </summary>
    private static bool IsSameProject(ResourceHit a, ResourceHit b, ResourceType type)
    {
        // 1) 必须来自不同的网站，同源不合并
        if (a.Source == b.Source) return false;

        // 2) Mod 加载器必须一致
        if (!SameField(a.Loaders, b.Loaders)) return false;

        // 3) 除光影外，支持的 MC 版本必须一致
        if (type != ResourceType.Shader && !SameField(a.GameVersions, b.GameVersions)) return false;

        // 4) 最近更新时间相差不超过一周
        if (a.Updated is { } au && b.Updated is { } bu &&
            Math.Abs((au - bu).TotalDays) > 7) return false;

        // 5) 原名、描述或 slug 的字母数字部分相同
        if (a.Name == b.Name) return true;
        if (!string.IsNullOrEmpty(a.Description) && a.Description == b.Description) return true;

        var leftSlug = Normalize(a.Slug);
        var rightSlug = Normalize(b.Slug);
        if (leftSlug.Length > 0 && leftSlug == rightSlug) return true;

        return false;
    }

    /// <summary>
    /// 比较两个已排序的逗号分隔串，任一为空时视为无法判定，按相同处理，
    /// 以免因缺少字段而把真实重复项当成两个项目。
    /// </summary>
    private static bool SameField(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return true;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 规范化项目名称用于比较：去掉括号内容、只保留字母数字、忽略大小写。
    /// 两个源对同一模组的命名常有差异，例如
    /// 「Cloth Config API」与「Cloth Config API (Fabric/Forge/NeoForge)」。
    /// </summary>
    private static string Normalize(string name)
    {
        var text = name;

        // 去掉括号及其内容
        var open = text.IndexOfAny(['(', '（']);
        if (open > 0) text = text[..open];

        return new string(text.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
    }

    /// <summary>
    /// 计算简单的文本匹配分，范围 0~1。
    /// 名称完全匹配得 1 分，名称包含关键词得 0.7，仅描述包含得 0.2。
    /// </summary>
    private static double MatchScore(ResourceHit hit, string query)
    {
        if (hit.Name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 1.0;

        if (hit.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) return 0.7;

        if (hit.Description.Contains(query, StringComparison.OrdinalIgnoreCase)) return 0.2;

        return 0;
    }

    /// <summary>把搜索结果转换成列表项。</summary>
    private static ResourceCard ToCard(ResourceHit hit)
    {
        // 有中文名就用中文名（数据里通常已带上原名，如「工业时代2 (Industrial Craft 2)」）
        var chineseName = LLCL.Core.Resources.ModNameTranslation.TryGetChineseName(hit.Slug);

        return new ResourceCard
        {
            Id = hit.Id,
            Name = chineseName ?? hit.Name,
            Summary = hit.Description,
            Source = hit.Source == ResourceSource.Modrinth ? "Modrinth" : "CurseForge",
            IconUrl = hit.IconUrl,
            Icon = CreateIcon(hit.IconUrl),
            Meta = $"下载 {FormatDownloads(hit.Downloads)}" +
                   (string.IsNullOrEmpty(hit.Author) ? string.Empty : $" · {hit.Author}")
        };
    }

    /// <summary>
    /// 由图标地址构造缩略图。BitmapImage 默认异步加载，
    /// 不会因为网络慢而卡住列表；失败也不影响其它内容显示。
    /// </summary>
    private static Microsoft.UI.Xaml.Media.ImageSource? CreateIcon(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            return new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(uri);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 后台为当前页的项目补中文简介。
    /// 每页最多 40 条，并发 6 个请求，取不到的保持原文。
    /// </summary>
    private async Task FillTranslationsAsync(List<ResourceCard> cards)
    {
        using var gate = new SemaphoreSlim(6);
        var hits = 0;

        var tasks = cards.Select(async card =>
        {
            if (string.IsNullOrWhiteSpace(card.Id)) return;

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 用列表里记录的来源判断该查哪个站点
                var source = card.Source == "Modrinth"
                    ? ResourceSource.Modrinth
                    : ResourceSource.CurseForge;

                var translated = await ResourceService
                    .GetTranslatedDescriptionAsync(source, card.Id)
                    .ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(translated)) return;

                Interlocked.Increment(ref hits);
                Dispatch(() => card.Translated = translated);
            }
            catch
            {
                // 翻译失败保持原文
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // 没有这条日志就无法判断「没显示」是没取到还是界面没更新
        Logger.Info($"[翻译] 本页 {cards.Count} 条，取到中文简介 {hits} 条");
    }

    private static string FormatDownloads(long count)
    {
        if (count >= 1_000_000) return $"{count / 1_000_000.0:F1}M";
        if (count >= 1_000) return $"{count / 1_000.0:F1}K";
        return count.ToString();
    }

    private async Task EnsureResourceFilesAsync()
    {
        if (_selectedResource is null || _resourceFiles.Count > 0) return;

        // 列表页下载不限定游戏版本，交由服务端返回默认排序的文件
        _resourceFiles = _selectedResource.Source == ResourceSource.Modrinth
            ? await ResourceService.GetModrinthFilesAsync(_selectedResource.Id, null, null)
            : await ResourceService.GetCurseForgeFilesAsync(_selectedResource.Id, null);
    }

    #endregion

    #region 拖入整合包

    /// <summary>
    /// 安装从窗口拖入的整合包文件。
    /// <para>
    /// 由主窗口在收到拖放时调用。这里负责：
    /// 读取元信息确定实例名 → 切到任务列表 → 交给下载队列执行，
    /// 让用户能像在线安装一样看到进度。
    /// </para>
    /// </summary>
    public async Task StartModpackInstallAsync(string archivePath)
    {
        ModpackInfo? info;
        try
        {
            info = ModpackInstaller.Inspect(archivePath);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "读取整合包失败");
            await ShowAsync("无法安装", "读取整合包失败：" + LLCL.Core.Link.FriendlyError.ToText(ex));
            return;
        }

        if (info is null)
        {
            await ShowAsync("无法识别",
                "这个压缩包不是可识别的整合包。\n\n" +
                "目前支持 Modrinth（modrinth.index.json）、\n" +
                "CurseForge（manifest.json）与 HMCL（modpack.json）格式。");
            return;
        }

        // 实例名：优先用整合包自带名称，去掉文件名不允许的字符
        var instanceId = new string((info.Name ?? "整合包")
            .Where(c => !Path.GetInvalidFileNameChars().Contains(c))
            .ToArray()).Trim();

        if (string.IsNullOrWhiteSpace(instanceId)) instanceId = "Modpack";

        // 重名时追加序号
        var versionsRoot = Paths.VersionsDir;
        var candidate = instanceId;
        var suffix = 2;
        while (Directory.Exists(Path.Combine(versionsRoot, candidate)))
        {
            candidate = $"{instanceId}-{suffix}";
            suffix++;
        }

        instanceId = candidate;

        // 切到任务列表，安装进度会由队列自动刷新到这里
        Dispatch(() => SelectSection("tasks"));

        var progress = MakeProgress();

        try
        {
            var finalState = await DownloadQueue.RunAsync(
                $"安装整合包 {info.Name}", DownloadTaskKind.Resource,
                async (_, token) =>
                {
                    await ModpackInstaller.InstallAsync(archivePath, instanceId, versionsRoot, progress, token);
                },
                default,
                instanceId);

            if (finalState == DownloadState.Canceled)
            {
                // 用户取消是正常行为，不该报成功也不该报失败
                SetStatus("已取消整合包安装");
                return;
            }

            SetStatus($"✓ 整合包已安装为版本「{instanceId}」，可在首页启动");

            // 触发版本列表刷新，让首页与左侧列表立即看到新实例
            VersionManager.NotifyChanged();
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消整合包安装");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "安装整合包失败");
            SetStatus("安装失败：" + LLCL.Core.Link.FriendlyError.ToText(ex));
        }
        finally
        {
            // 本地整合包这条路径以前没有 finally 清理：
            // 用户取消或失败后，versions 下会留下一个只铺了 overrides、
            // 没有版本 JSON 的半成品目录，在版本列表里显示成「损坏」，
            // 用户还得自己去删。
            ModpackInstaller.CleanupArtifacts(instanceId, null, versionsRoot);

            RefreshTasks();
        }
    }

    #endregion

    #region 安装 / 下载

    /// <summary>
    /// 底部「下载并安装」按钮。按当前分类分发到对应流程：
    /// 加载器页装加载器，资源页装资源，原版页装原版。
    /// </summary>
    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        switch (_section)
        {
            case "loader":
                InstallLoader_Click(sender, e);
                break;
            case "mod" or "modpack" or "resourcepack" or "shader":
                _ = InstallResourceAsync();
                break;
            default:
                if (_selectedVersion is not null) _ = InstallVanillaAsync();
                break;
        }
    }

    private async Task InstallVanillaAsync()
    {
        BeginBusy();
        var progress = MakeProgress();
        var cts = _cts;
        if (cts is null) { EndBusy(); return; }

        try
        {
            var vanillaState = await DownloadQueue.RunAsync($"安装 {_selectedVersion}", DownloadTaskKind.Vanilla,
                async (_, token) =>
                {
                    await VanillaInstaller.InstallAsync(_selectedVersion!, Paths.VersionsDir, progress, token);
                }, cts.Token, _selectedVersion);

            // 取消返回 Canceled 而不抛异常：此时不能把版本记成上次启动目标，
            // 否则下次启动默认选中一个没装完的版本，直接失败。
            if (vanillaState == DownloadState.Canceled)
            {
                SetStatus("已取消安装");
                return;
            }

            LauncherConfig.Current.LastInstance = _selectedVersion;
            LauncherConfig.Current.Save();

            SetStatus($"✓ {_selectedVersion} 安装完成");
            DetailButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消并清理临时文件");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, $"安装 {_selectedVersion} 失败");
            SetStatus("安装失败：" + LLCL.Core.Link.FriendlyError.ToText(ex));
        }
        finally
        {
            EndBusy();
            RefreshTasks();
        }
    }

    /// <summary>
    /// 弹出「安装到哪个版本」选择框，返回用户选中的已安装版本。
    /// 与原版下载流程保持一致，避免依赖左侧列表的选中项
    /// （那个列表属于「原版游戏」面板，在模组分类下是空的）。
    /// </summary>
    private async Task<string?> PickTargetVersionAsync()
    {
        var installed = VersionLoader.GetInstalledVersions();
        if (installed.Count == 0)
        {
            await ShowAsync("没有可用版本", "请先在「原版游戏」中安装一个版本。");
            return null;
        }

        // 按资源类型挑出「装得进去」的版本：
        // 模组 / 整合包要求对应加载器，资源包和光影原版即可。
        // 之前把全部版本都列出来，用户很容易选到原版去装模组，装完游戏不认。
        var type = _selectedResource?.Type ?? _resourceType;
        var wanted = type switch
        {
            ResourceType.Mod or ResourceType.Modpack => _resourceLoader,
            _ => null
        };

        var candidates = installed;
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var matched = installed
                .Where(id => VersionMatchesLoader(id, wanted))
                .ToList();

            if (matched.Count > 0) candidates = matched;
            else
            {
                await ShowAsync("没有匹配的版本",
                    $"没有找到使用 {wanted} 的版本。\n" +
                    $"请先安装一个 {wanted} 版本，或在列表中把「加载器」改为全部。");
                return null;
            }
        }

        var combo = new ComboBox
        {
            ItemsSource = candidates,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        var dialog = new ContentDialog
        {
            Title = "安装到哪个版本？",
            Content = combo,
            PrimaryButtonText = "继续",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        return combo.SelectedItem as string;
    }

    /// <summary>判断某个已安装版本是否使用指定加载器。</summary>
    private static bool VersionMatchesLoader(string versionId, string loader)
    {
        try
        {
            var (name, _) = VersionManager.DetectLoader(VersionLoader.Load(versionId));
            return string.Equals(name, loader, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task InstallResourceAsync()
    {
        if (_selectedResource is null)
        {
            await ShowAsync("未选择资源", "请先在列表中搜索并选择一个资源。");
            return;
        }

        var targetVersion = await PickTargetVersionAsync();
        if (targetVersion is null) return;

        BeginBusy();
        var progress = MakeProgress();
        var cts = _cts;
        if (cts is null) { EndBusy(); return; }

        try
        {
            await EnsureResourceFilesAsync();

            if (_resourceFiles.Count == 0)
            {
                SetStatus("没有找到可下载的文件");
                return;
            }

            var file = _resourceFiles[0];
            var type = _selectedResource.Type;

            var resourceState = await DownloadQueue.RunAsync($"下载 {file.FileName}", DownloadTaskKind.Resource,
                async (_, token) =>
                {
                    await ResourceService.DownloadToVersionAsync(file, targetVersion, type, progress, token);
                }, cts.Token, targetVersion);

            if (resourceState == DownloadState.Canceled)
            {
                SetStatus("已取消下载");
                return;
            }

            SetStatus($"✓ 已下载 {file.FileName} 到 {targetVersion}");
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消并清理临时文件");
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "下载社区资源失败");
            SetStatus("下载失败：" + LLCL.Core.Link.FriendlyError.ToText(ex));
        }
        finally
        {
            EndBusy();
            RefreshTasks();
        }
    }

    #endregion

    #region 下载任务管理

    private void OnVersionsChanged() => Dispatch(RefreshTasks);
    private void OnQueueChanged() => Dispatch(() =>
    {
        RefreshTasks();
        SyncActiveProgress();
    });

    private void OnQueueProgress(DownloadTask task) => Dispatch(() =>
    {
        var card = _tasks.FirstOrDefault(t => t.Id == task.Id);

        var running = task.State is DownloadState.Running or DownloadState.Paused or DownloadState.Idle;

        // 按钮文案按最终状态区分：
        // 进行中 → 取消；正常取消或已完成 → 删除任务；出错 → 清理。
        // 用户看着「清理」会以为是出错，正常结束的任务不该出现这个词。
        var actionLabel = task.State switch
        {
            DownloadState.Failed => "清理",
            DownloadState.Canceled or DownloadState.Completed => "删除任务",
            _ => "取消"
        };

        if (card is null)
        {
            // 新任务：补进列表，否则进度无处可写
            card = new TaskCard
            {
                Id = task.Id,
                Title = task.Title,
                Detail = task.ProgressText,
                State = task.StateText,
                Ratio = task.Ratio,
                ActionLabel = actionLabel,
                CanTogglePause = running,
                IsIndeterminate = task.IsIndeterminate
            };
            _tasks.Add(card);
        }
        else
        {
            card.Detail = task.ProgressText;
            card.State = task.StateText;
            card.Ratio = task.Ratio;
            card.ActionLabel = actionLabel;
            card.CanTogglePause = running;
            card.IsIndeterminate = task.IsIndeterminate;
        }

        // 按钮状态跟随真实任务；进度本身只在「下载任务」页展示。
        // 注意这里不要动 _busy：它是「本页有安装流程正在执行」的标记，
        // 由 BeginBusy / EndBusy 成对维护。之前在这里设 _busy = true 却从不复位，
        // 一旦任务被取消，_busy 就永远是 true，之后点下载全被
        // Install_Click 的 if (_busy) return 拦掉，表现为按钮变灰、点了没反应。
        if (task.State is DownloadState.Running or DownloadState.Paused)
        {
            CancelButton.Visibility = Visibility.Visible;
            PauseButton.Visibility = Visibility.Visible;
            PauseButton.Content = task.State == DownloadState.Paused ? "继续" : "暂停";
            // 不要在这里写日志：这个回调每 500ms 触发一次，
            // 写日志会把「339.2 MB / 339.2 MB」这类重复行刷到几 MB。
        }
    });

    private void RefreshTasks()
    {
        // 增量同步，避免每次刷新都 Clear 重建整张列表：
        // 队列每 500ms 广播一次进度，清空重建会让 ListView 反复重绘而闪烁。

        var source = DownloadQueue.Tasks;

        // 移除队列中已不存在的任务
        for (var i = _tasks.Count - 1; i >= 0; i--)
        {
            if (!source.Any(t => t.Id == _tasks[i].Id))
                _tasks.RemoveAt(i);
        }

        // 更新已有任务 / 追加新任务
        foreach (var task in source)
        {
            var card = _tasks.FirstOrDefault(t => t.Id == task.Id);
            if (card is null)
            {
                _tasks.Add(new TaskCard
                {
                    Id = task.Id,
                    Title = task.Title,
                    Detail = task.ProgressText,
                    State = task.StateText,
                    Ratio = task.Ratio
                });
            }
            else
            {
                card.Detail = task.ProgressText;
                card.State = task.StateText;
                card.Ratio = task.Ratio;
            }
        }

        SyncActiveProgress();
    }

    /// <summary>
    /// 根据队列中真实运行的任务，同步底部的按钮状态。
    /// <para>
    /// 这里<b>绝不能</b>去改 _busy。_busy 表示「本页有一个安装流程正卡在 await 上」，
    /// 只能由 BeginBusy / EndBusy 成对维护。之前在这里设 _busy = true，
    /// 但任务被取消或自行结束时代码不会再走 EndBusy，_busy 就永久停在 true，
    /// 之后 Install_Click 的 if (_busy) return 会把所有下载入口全部挡死——
    /// 表现就是取消一次之后，原版和加载器的按钮都点不动了。
    /// </para>
    /// </summary>
    private void SyncActiveProgress()
    {
        var active = DownloadQueue.Tasks.FirstOrDefault(t =>
            t.State is DownloadState.Running or DownloadState.Paused);

        if (active is null)
        {
            // 任务都结束了：把底部按钮恢复成「空闲」样子。
            // 只有本页自己没在跑安装流程时才动按钮，避免和 InstallResourceAsync
            // 的 finally 抢状态。
            if (_busy) return;

            CancelButton.Visibility = Visibility.Collapsed;
            PauseButton.Visibility = Visibility.Collapsed;
            InstallButton.IsEnabled = CanInstallCurrentSection();
            return;
        }

        CancelButton.Visibility = Visibility.Visible;
        PauseButton.Visibility = Visibility.Visible;
        PauseButton.Content = active.State == DownloadState.Paused ? "继续" : "暂停";
        InstallButton.IsEnabled = false;
    }

    /// <summary>当前分类下「下载并安装」按钮是否该可用。</summary>
    private bool CanInstallCurrentSection() => _section switch
    {
        "loader" => SelectedMcVersion() is not null && SelectedLoaderVersion() is not null,
        "mod" or "modpack" or "resourcepack" or "shader" => _selectedResource is not null,
        "tasks" => false,
        _ => _selectedVersion is not null
    };

    /// <summary>按当前选择刷新底部安装按钮。安装进行中一律置灰。</summary>
    private void UpdateInstallButtonState()
    {
        if (InstallButton is null) return;
        InstallButton.IsEnabled = !_busy && CanInstallCurrentSection();
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        DownloadQueue.Pause();
        RefreshTasks();
    }

    private void ResumeAll_Click(object sender, RoutedEventArgs e)
    {
        DownloadQueue.Resume();
        RefreshTasks();
    }

    private void PruneTasks_Click(object sender, RoutedEventArgs e)
    {
        DownloadQueue.PruneFinished();
        RefreshTasks();
    }

    private void PauseTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;

        var task = DownloadQueue.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null) return;

        if (task.State == DownloadState.Paused) DownloadQueue.Resume(id);
        else DownloadQueue.Pause(id);

        RefreshTasks();
    }

    private void CancelTask_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;

        var task = DownloadQueue.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null) return;

        // 已结束的任务只需从列表移除；进行中的任务由下载器自行清理 .part 临时文件。
        // 两种情况都只影响这一条记录，不会动到同版本里的其它资源。
        var wasRunning = task.State is DownloadState.Running or DownloadState.Idle
            or DownloadState.Paused;

        DownloadQueue.CancelAndRemove(id);
        RefreshTasks();

        SetStatus(wasRunning
            ? $"已取消「{task.Title}」"
            : $"已从列表移除「{task.Title}」");
    }

    #endregion

    #region 通用

    private void BeginBusy()
    {
        _busy = true;
        InstallButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        PauseButton.Visibility = Visibility.Visible;
        PauseButton.Content = "暂停";
        _cts = new CancellationTokenSource();

        // 点击下载后立刻切到「下载任务」页，用户马上能看到进度。
        // 之前是靠进度回调里延迟切换，但整合包安装前半段没有下载器、
        // 进度回调不一定会及时触发，看起来就像点了没反应。
        // 现在 SyncActiveProgress 不再改 _busy / _cts，切换是安全的。
        if (_section != "tasks") SelectSection("tasks");
    }

    private void EndBusy()
    {
        _busy = false;
        CancelButton.Visibility = Visibility.Collapsed;
        PauseButton.Visibility = Visibility.Collapsed;

        _cts?.Dispose();
        _cts = null;

        // 按钮可用性由当前选择决定，不再无条件置 true：
        // 取消之后如果当前没有选中任何项，直接置 true 会让用户点了个空操作。
        UpdateInstallButtonState();

        // 任务列表可能还有别的任务在跑，按真实状态同步按钮
        RefreshTasks();
    }

    /// <summary>
    /// 记录一条流程状态。
    /// <para>
    /// 界面上不再有全局状态行——每个任务自己就在「下载任务」页显示阶段文字与错误，
    /// 再多一行反而和卡片内容重复。这里只落日志，便于事后排查。
    /// </para>
    /// </summary>
    private static void SetStatus(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        Logger.Info("[下载] " + message);
    }

    private IProgress<(string step, double ratio)> MakeProgress() =>
        new Progress<(string step, double ratio)>(p =>
        {
            // 这个回调每秒会被调用好几次（下载器按 500ms 上报），
            // 这里<b>不要</b>写日志：之前误把状态行改成 SetStatus 后，
            // 日志被「339.2 MB / 339.2 MB」这类重复行刷到几 MB，
            // 既拖慢界面也把真正有用的信息淹没了。
            //
            // 两件事：
            // 1. 把阶段比例转给当前任务（ratio >= 0 时）。
            //    装原版 / 装整合包 / 装加载器都会这么做，进度条才有阶段推进。
            // 2. 约定：ratio < 0 表示该阶段没有进度可言（例如运行 Forge 安装器），
            //    切成滚动条。
            var indeterminate = p.ratio < 0;

            if (!indeterminate) DownloadQueue.ReportProgress(p.step, p.ratio);

            DownloadQueue.SetIndeterminate(indeterminate ? p.step : null);
        });

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        var task = DownloadQueue.Tasks.FirstOrDefault(t =>
            t.State is DownloadState.Running or DownloadState.Paused);
        if (task is null) return;

        if (task.State == DownloadState.Paused)
        {
            DownloadQueue.Resume(task.Id);
            PauseButton.Content = "暂停";
            SetStatus("已继续下载");
        }
        else
        {
            DownloadQueue.Pause(task.Id);
            PauseButton.Content = "继续";
            SetStatus("已暂停下载，点击“继续”恢复");
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        // 取消当前所有未完成的下载，只清理各自的临时文件，不做版本级删除。
        _cts?.Cancel();
        DownloadQueue.Cancel();
        SetStatus("已取消下载");
    }

    private void SourceSettings_Click(object sender, RoutedEventArgs e) => MainWindow.Instance?.Navigate("settings");

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Paths.VersionsDir);
            Process.Start(new ProcessStartInfo { FileName = Paths.MinecraftDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn($"打开目录失败: {ex.Message}");
        }
    }

    private void Dispatch(Action action)
    {
        if (DispatcherQueue is null) return;
        DispatcherQueue.TryEnqueue(() => action());
    }

    private async Task ShowAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "确定",
            XamlRoot = XamlRoot
        };
        await dialog.ShowAsync();
    }

    #endregion
}































