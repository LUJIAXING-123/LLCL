using LLCL.Core;
using LLCL.Core.Account;
using LLCL.Services;
using LLCL.Core.Minecraft;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLCL.Pages;

/// <summary>设置页（无主题修改项）。</summary>
public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            SettingsNav.SelectedItem = SettingsNav.MenuItems[0];
            Show("account");
        };
    }

    private void SettingsNav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
            Show(tag);
    }

    private void Show(string tag)
    {
        var config = LauncherConfig.Current;
        var panel = new StackPanel { Spacing = 16 };

        switch (tag)
        {
            case "account": BuildAccount(panel, config); break;
            case "launch": BuildLaunch(panel, config); break;
            case "download": BuildDownload(panel, config); break;
            case "link": BuildLink(panel, config); break;
            default: BuildLauncher(panel, config); break;
        }

        SettingsFrame.Content = new ScrollViewer
        {
            Content = new Grid
            {
                Padding = new Thickness(24, 8, 24, 24),
                MaxWidth = 760,
                HorizontalAlignment = HorizontalAlignment.Left,
                Children = { panel }
            },
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
    }

    private static TextBlock Header(string text) => new()
    {
        Text = text,
        FontSize = 16,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, 4, 0, 0)
    };

    private static TextBlock Hint(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        TextWrapping = TextWrapping.Wrap
    };

    private static void Save() => LauncherConfig.Current.Save();

    /// <summary>
    /// 应用代理设置。只在失焦 / 回车时调用——逐字符调 SetProxy 会反复重建
    /// HttpClient，把正在跑的下载全部打断。
    /// </summary>
    private static void ApplyProxy(string? text)
    {
        var trimmed = text?.Trim() ?? string.Empty;
        var config = LauncherConfig.Current;

        if (config.ProxyUrl == trimmed) return;

        config.ProxyUrl = trimmed;
        Save();

        try
        {
            LLCL.Core.Net.Http.SetProxy(trimmed.Length == 0 ? null : trimmed);
        }
        catch (Exception ex)
        {
            Logger.Warn($"应用代理失败: {ex.Message}");
        }
    }

    private static ToggleSwitch CreateToggle(string header, bool value, Action<bool> apply)
    {
        var toggle = new ToggleSwitch { Header = header, IsOn = value };
        toggle.Toggled += (_, _) =>
        {
            apply(toggle.IsOn);
            Save();
        };
        return toggle;
    }

    private static NumberBox CreateNumber(string header, double value, double min, double max,
        Action<int> apply)
    {
        var box = new NumberBox
        {
            Header = header,
            Value = value,
            Minimum = min,
            Maximum = max,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        box.ValueChanged += (_, args) =>
        {
            if (double.IsNaN(args.NewValue)) return;
            apply((int)args.NewValue);
            Save();
        };
        return box;
    }

    private static TextBox CreateText(string header, string value, Action<string> apply,
        string? placeholder = null, bool multiline = false)
    {
        var box = new TextBox
        {
            Header = header,
            Text = value,
            PlaceholderText = placeholder ?? string.Empty,
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap
        };
        if (multiline) box.Height = 90;
        box.TextChanged += (_, _) =>
        {
            apply(box.Text);
            Save();
        };
        return box;
    }

    #region 账号

    private void BuildAccount(StackPanel panel, LauncherConfig config)
    {
        panel.Children.Add(Header("账号"));
        panel.Children.Add(Hint("支持离线账号、微软正版账号和第三方皮肤站账号。"));

        // ---------- 账号列表 ----------
        var listPanel = new StackPanel { Spacing = 8 };
        panel.Children.Add(listPanel);

        void RebuildAccountList()
        {
            listPanel.Children.Clear();

            var accounts = AccountManager.Accounts;
            if (accounts.Count == 0)
            {
                listPanel.Children.Add(Hint("还没有添加账号，点下方按钮添加。"));
                return;
            }

            var selectedId = AccountManager.SelectedId;

            foreach (var account in accounts)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var radio = new RadioButton
                {
                    Content = account.DisplayText,
                    GroupName = "llcl-account",
                    IsChecked = account.Id == selectedId,
                    VerticalAlignment = VerticalAlignment.Center
                };
                radio.Checked += (_, _) => AccountManager.SelectedId = account.Id;

                var del = new Button
                {
                    Content = "删除",
                    VerticalAlignment = VerticalAlignment.Center
                };
                del.Click += (_, _) =>
                {
                    AccountManager.Remove(account.Id);
                    RebuildAccountList();
                };

                Grid.SetColumn(radio, 0);
                Grid.SetColumn(del, 2);
                row.Children.Add(radio);
                row.Children.Add(del);
                listPanel.Children.Add(row);
            }
        }

        RebuildAccountList();

        // ---------- 添加账号 ----------
        panel.Children.Add(Header("添加账号"));

        var offlineBox = new TextBox
        {
            Header = "离线用户名",
            Text = config.OfflineUserName,
            PlaceholderText = "Player",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        panel.Children.Add(offlineBox);

        var addOffline = new Button { Content = "添加离线账号", Margin = new Thickness(0, 4, 0, 0) };
        addOffline.Click += (_, _) =>
        {
            var name = offlineBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name)) name = "Player";
            config.OfflineUserName = name;
            Save();

            AccountManager.Add(AccountManager.CreateOffline(name));
            RebuildAccountList();
        };
        panel.Children.Add(addOffline);

        var msButton = new Button { Content = "使用微软账号登录", Margin = new Thickness(0, 12, 0, 0) };
        msButton.Click += async (_, _) =>
        {
            msButton.IsEnabled = false;
            try
            {
                var ok = await AccountLoginDialog.LoginMicrosoftAsync(XamlRoot);
                if (ok) RebuildAccountList();
            }
            finally
            {
                msButton.IsEnabled = true;
            }
        };
        panel.Children.Add(msButton);

        var tpButton = new Button { Content = "使用第三方账号登录", Margin = new Thickness(0, 8, 0, 0) };
        tpButton.Click += async (_, _) =>
        {
            tpButton.IsEnabled = false;
            try
            {
                var ok = await AccountLoginDialog.LoginThirdPartyAsync(XamlRoot);
                if (ok) RebuildAccountList();
            }
            finally
            {
                tpButton.IsEnabled = true;
            }
        };
        panel.Children.Add(tpButton);
    }

    #endregion

    #region 启动

    private void BuildLaunch(StackPanel panel, LauncherConfig config)
    {
        panel.Children.Add(Header("启动"));

        panel.Children.Add(CreateNumber("最大内存 (MB，0 = 自动)", config.MaxMemoryMb, 0, 32768,
            v => config.MaxMemoryMb = v));
        panel.Children.Add(CreateNumber("最小内存 (MB)", config.MinMemoryMb, 128, 4096,
            v => config.MinMemoryMb = v));

        panel.Children.Add(CreateToggle("自动选择 Java", config.AutoSelectJava,
            v => config.AutoSelectJava = v));

        panel.Children.Add(CreateText("Java 路径（自动选择关闭时使用）", config.JavaPath ?? string.Empty,
            v => config.JavaPath = string.IsNullOrWhiteSpace(v) ? null : v.Trim(),
            @"C:\Program Files\Java\jdk-21\bin\javaw.exe"));

        panel.Children.Add(CreateToggle("全屏启动", config.Fullscreen, v => config.Fullscreen = v));

        panel.Children.Add(CreateText("额外 JVM 参数（空格分隔）", string.Join(' ', config.ExtraJvmArgs),
            v => config.ExtraJvmArgs = v.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

        panel.Children.Add(CreateText("额外游戏参数（空格分隔）", string.Join(' ', config.ExtraGameArgs),
            v => config.ExtraGameArgs = v.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

        panel.Children.Add(CreateToggle("启动前自动补全缺失文件", config.AutoRepairFiles,
            v => config.AutoRepairFiles = v));

        // Java 检测放到后台线程，绝不阻塞 UI
        panel.Children.Add(Header("检测到的 Java"));
        var javaList = new ListView { MaxHeight = 180, SelectionMode = ListViewSelectionMode.None };
        var loading = Hint("正在后台检测 Java…");
        panel.Children.Add(javaList);
        panel.Children.Add(loading);

        _ = LoadJavaAsync(javaList, loading);

        // ---------- 版本隔离 ----------
        panel.Children.Add(Header("版本隔离"));
        panel.Children.Add(Hint(
            "与 PCL 的「版本隔离」一致：隔离后每个版本使用各自的 mods 与存档目录。\n" +
            "单个版本可在其版本设置中单独覆盖。"));

        var isolationCombo = new ComboBox
        {
            Header = "默认隔离方案",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        isolationCombo.Items.Add("关闭：所有版本共享 .minecraft 根目录");
        isolationCombo.Items.Add("仅隔离可安装 Mod 的版本");
        isolationCombo.Items.Add("仅隔离非正式版（快照 / 远古版本）");
        isolationCombo.Items.Add("隔离非正式版与可安装 Mod 的版本");
        isolationCombo.Items.Add("隔离所有版本");

        isolationCombo.SelectedIndex = Math.Clamp((int)config.VersionIsolationMode, 0, 4);
        isolationCombo.SelectionChanged += (_, _) =>
        {
            config.VersionIsolationMode = (VersionIsolationMode)Math.Max(0, isolationCombo.SelectedIndex);
            Save();
        };
        panel.Children.Add(isolationCombo);

        var openVersions = new Button { Content = "打开版本目录", Margin = new Thickness(0, 4, 0, 0) };
        openVersions.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(Paths.VersionsDir);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Paths.VersionsDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.Warn($"打开版本目录失败: {ex.Message}");
            }
        };
        panel.Children.Add(openVersions);
    }

    private static async Task LoadJavaAsync(ListView list, TextBlock loading)
    {
        try
        {
            var javas = await JavaScanner.ScanAsync(true);
            list.Items.Clear();
            foreach (var java in javas)
                list.Items.Add($"{java.Display} — {java.Path}");

            loading.Text = javas.Count == 0
                ? "未检测到 Java，请安装 Java 或手动指定路径。"
                : $"共检测到 {javas.Count} 个 Java 运行时";
        }
        catch (Exception ex)
        {
            loading.Text = "检测 Java 失败：" + ex.Message;
        }
    }

    #endregion

    #region 下载

    private void BuildDownload(StackPanel panel, LauncherConfig config)
    {
        panel.Children.Add(Header("下载"));

        panel.Children.Add(CreateNumber("下载线程数", config.DownloadThreads, 1, 256,
            v => config.DownloadThreads = v));
        panel.Children.Add(CreateNumber("重试次数", config.DownloadRetry, 1, 10,
            v => config.DownloadRetry = v));
        panel.Children.Add(CreateNumber("限速 (KB/s，0 = 不限速)", config.DownloadSpeedLimitKb, 0, 102400,
            v => config.DownloadSpeedLimitKb = v));

        // ---------- 代理 ----------
        var proxy = new TextBox
        {
            Header = "HTTP 代理（留空 = 直连）",
            PlaceholderText = "http://127.0.0.1:7890",
            Text = config.ProxyUrl
        };
        // 失焦（或按回车）才生效，不要用 TextChanged：
        // 每敲一个字符就 SetProxy 会重建 HttpClient，打断所有在途请求（下载直接断流），
        // 并且每敲一下同步写一次配置文件。
        proxy.LostFocus += (_, _) => ApplyProxy(proxy.Text);
        proxy.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) ApplyProxy(proxy.Text);
        };
        panel.Children.Add(proxy);
        panel.Children.Add(Hint("仅影响启动器自身的下载与查询，不影响游戏。填写后离开输入框即生效。"));

        // ---------- 分类型下载源 ----------
        panel.Children.Add(Header("下载源"));

        var cross = new ToggleSwitch
        {
            Header = "多源交叉下载",
            OnContent = "开启（各源并行，吞吐更高）",
            OffContent = "关闭（只走首选源）",
            IsOn = config.EffectiveSources.CrossSource
        };
        cross.Toggled += (_, _) =>
        {
            config.EffectiveSources.CrossSource = cross.IsOn;
            Save();
        };
        panel.Children.Add(cross);

        panel.Children.Add(CreateText("自定义镜像地址（留空则不参与）",
            config.CustomSourceUrl, v => config.CustomSourceUrl = v.Trim(),
            "https://bmclapi2.bangbang93.com"));

        AddSourceGroup(panel, "资源文件 (assets)", config.EffectiveSources.Assets);
        AddSourceGroup(panel, "游戏与库文件", config.EffectiveSources.Game);
        AddSourceGroup(panel, "模组加载器", config.EffectiveSources.Loader);

        panel.Children.Add(CreateText("提示",
            "资源文件走官方 CDN 通常更快；版本与加载器元数据走 BMCLAPI 更快。",
            _ => { }, null, true));
    }

    /// <summary>为一个文件类型生成一组"源开关+地址"编辑控件。</summary>
    private void AddSourceGroup(StackPanel panel, string title, List<SourceOption> list)
    {
        var groupHeader = new TextBlock
        {
            Text = title,
            Margin = new Thickness(0, 16, 0, 8),
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"]
        };
        panel.Children.Add(groupHeader);

        foreach (var opt in list.OrderBy(o => o.Priority).ToList())
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 4), ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var url = new TextBox
            {
                Text = opt.BaseUrl,
                PlaceholderText = "https://...",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            url.LostFocus += (_, _) =>
            {
                opt.BaseUrl = url.Text.Trim();
                Save();
            };

            var enabled = new CheckBox
            {
                Content = opt.Name,
                IsChecked = opt.Enabled,
                MinWidth = 110
            };
            enabled.Checked += (_, _) => { opt.Enabled = true; Save(); };
            enabled.Unchecked += (_, _) =>
            {
                // 至少保留一个启用源，否则无法下载
                if (list.Count(o => o.Enabled) <= 1 && opt.Enabled)
                {
                    enabled.IsChecked = true;
                    return;
                }
                opt.Enabled = false;
                Save();
            };

            Grid.SetColumn(enabled, 1);
            row.Children.Add(url);
            row.Children.Add(enabled);
            panel.Children.Add(row);
        }
    }

    #endregion

    #region 联机

    private void BuildLink(StackPanel panel, LauncherConfig config)
    {
        panel.Children.Add(Header("联机"));

        panel.Children.Add(CreateText("联机显示名", config.LobbyUserName,
            v => config.LobbyUserName = v.Trim(), "留空则使用离线用户名"));

        panel.Children.Add(CreateText("中继服务器", config.EasyTierRelay,
            v => config.EasyTierRelay = v.Trim()));

        panel.Children.Add(CreateText("额外中继节点（分号分隔）", config.ExtraRelayNodes,
            v => config.ExtraRelayNodes = v,
            "tcp://public2.easytier.cn:54321;tcp://public.easytier.top:11010", true));

        panel.Children.Add(CreateToggle("强制走中继（关闭 P2P）", config.ForceRelay,
            v => config.ForceRelay = v));

        // 默认开启。关掉会退回按跳数选路，中继通常抢先建立，
        // 结果就是全程绕中继、更容易断。
        panel.Children.Add(CreateToggle("优先选择低延迟路径（推荐）", config.LinkLatencyFirst,
            v => config.LinkLatencyFirst = v));

        panel.Children.Add(CreateToggle("启用 IPv6", config.EnableIPv6, v => config.EnableIPv6 = v));
        panel.Children.Add(CreateToggle("自动检查并更新 EasyTier 内核", config.AutoUpdateEasyTier,
            v => config.AutoUpdateEasyTier = v));

        var versions = LLCL.Core.Link.EasyTierCore.GetInstalledVersions();
        var info = Hint(versions.Count == 0
            ? "尚未安装 EasyTier 内核，首次联机时自动下载。"
            : "已安装内核：" + string.Join("、", versions));

        var updateButton = new Button { Content = "立即检查更新", Margin = new Thickness(0, 8, 0, 0) };
        updateButton.Click += async (_, _) =>
        {
            updateButton.IsEnabled = false;
            info.Text = "正在检查更新...";
            try
            {
                var latest = await LLCL.Core.Link.EasyTierCore.CheckUpdateAsync(true);
                info.Text = latest is null
                    ? "已是最新版本：" + string.Join("、", LLCL.Core.Link.EasyTierCore.GetInstalledVersions())
                    : "已更新到 " + latest;
            }
            catch (Exception ex)
            {
                info.Text = "更新失败：" + ex.Message;
            }
            finally
            {
                updateButton.IsEnabled = true;
            }
        };

        panel.Children.Add(info);
        panel.Children.Add(updateButton);
    }

    #endregion

    #region 启动器

    private void BuildLauncher(StackPanel panel, LauncherConfig config)
    {
        panel.Children.Add(Header("启动器"));

        panel.Children.Add(Hint(Paths.IsPortable
            ? $"游戏目录与 PCL 相同（{Paths.MinecraftFolderName}），启动器配置、日志、缓存等存放在 {Paths.DataFolderName} 文件夹。"
            : $"启动器目录不可写，配置改存至 {Paths.DataRoot}，游戏目录为 {Paths.MinecraftDir}。"));

        var mcDirBox = new TextBox
        {
            Header = $"游戏目录（留空则使用 exe 同级 {Paths.MinecraftFolderName}）",
            Text = config.CustomMinecraftDir ?? Paths.MinecraftDir,
            PlaceholderText = Path.Combine(Paths.LauncherDir, Paths.MinecraftFolderName)
        };
        // 同样是失焦生效：用 TextChanged 时输入到一半就会把下载写到错误目录，
        // 而且清空输入框不会还原默认值，要重启才一致。
        void ApplyGameDir(string text)
        {
            var trimmed = text?.Trim() ?? string.Empty;

            config.CustomMinecraftDir = trimmed.Length == 0 ? null : trimmed;

            // 清空时必须回退到默认目录，否则运行时仍指着上一份自定义路径
            Paths.SetMinecraftDir(config.CustomMinecraftDir is null
                ? Path.Combine(Paths.LauncherDir, Paths.MinecraftFolderName)
                : config.CustomMinecraftDir);

            Save();
        }

        mcDirBox.LostFocus += (_, _) => ApplyGameDir(mcDirBox.Text);
        mcDirBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) ApplyGameDir(mcDirBox.Text);
        };
        panel.Children.Add(mcDirBox);
        panel.Children.Add(new TextBox
        {
            Header = $"{Paths.DataFolderName} 文件夹（配置 / 日志 / 缓存 / 工具）",
            Text = Paths.DataRoot,
            IsReadOnly = true
        });

        panel.Children.Add(CreateToggle("窗口使用云母（Mica）材质（重启生效）", config.UseMica,
            v => config.UseMica = v));

        var openLogs = new Button { Content = "打开日志目录", Margin = new Thickness(0, 8, 0, 0) };
        openLogs.Click += (_, _) =>
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Paths.LogDir,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Logger.Warn($"打开日志目录失败: {ex.Message}");
            }
        };
        panel.Children.Add(openLogs);

        // ---- 更新与诊断 ----
        panel.Children.Add(Header("更新与诊断"));

        panel.Children.Add(CreateToggle("启动时自动检查更新", LauncherConfig.Current.AutoCheckUpdate,
            v => LauncherConfig.Current.AutoCheckUpdate = v));

        var checkUpdate = new Button
        {
            Content = "检查更新",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        checkUpdate.Click += async (_, _) => await CheckUpdateAsync(checkUpdate);
        panel.Children.Add(checkUpdate);

        var exportDiag = new Button
        {
            Content = "导出日志与诊断信息",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        exportDiag.Click += async (_, _) => await ExportDiagnosticsAsync(exportDiag);
        panel.Children.Add(exportDiag);

        panel.Children.Add(Hint(
            "诊断包包含最近三天的日志、启动器配置与版本清单。" +
            "其中访问令牌等敏感字段会自动替换成 ***，可以放心发给他人排查问题。"));
    }

    /// <summary>检查更新。有新版本时给出下载入口，而不是静默替换。</summary>
/// <summary>简单消息对话框。</summary>
    private async Task ShowAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "确定",
            XamlRoot = XamlRoot
        };

        await dialog.ShowAsync();
    }

    private async Task CheckUpdateAsync(Button button)
    {
        button.IsEnabled = false;

        try
        {
            var result = await LLCL.Core.Update.UpdateService.CheckAsync();

            if (result.Error is not null)
            {
                await ShowAsync("检查更新失败", result.Error);
                return;
            }

            if (!result.HasUpdate)
            {
                await ShowAsync("已是最新版本", $"当前版本 {LauncherInfo.Version} 已经是最新的。");
                return;
            }

            var dialog = new ContentDialog
            {
                Title = $"发现新版本 {result.LatestTag}",
                Content = new TextBlock
                {
                    Text = $"当前版本：{LauncherInfo.Version}\n" +
                           $"最新版本：{result.LatestTag}\n\n是否打开下载页面？",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "打开下载页",
                CloseButtonText = "稍后",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            if (!string.IsNullOrWhiteSpace(result.PageUrl))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = result.PageUrl,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "检查更新失败");
            await ShowAsync("检查更新失败", LLCL.Core.Link.FriendlyError.ToText(ex));
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async Task ExportDiagnosticsAsync(Button button)
    {
        button.IsEnabled = false;
        button.Content = "正在导出…";

        try
        {
            var path = await Task.Run(() => LLCL.Core.Diagnostics.DiagnosticsExporter.Export());

            var dialog = new ContentDialog
            {
                Title = "导出完成",
                Content = new TextBlock
                {
                    Text = $"诊断包已保存到：\n{path}\n\n是否打开所在文件夹？",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "打开文件夹",
                CloseButtonText = "关闭",
                XamlRoot = XamlRoot
            };

            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.GetDirectoryName(path)!,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "导出诊断包失败");
            await ShowAsync("导出失败", LLCL.Core.Link.FriendlyError.ToText(ex));
        }
        finally
        {
            button.IsEnabled = true;
            button.Content = "导出日志与诊断信息";
        }
    }

    #endregion
}




