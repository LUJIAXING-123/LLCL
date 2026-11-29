using LLCL.Core;
using LLCL.Core.Link;
using LLCL.Core.Minecraft;
using Microsoft.UI.Xaml;

namespace LLCL.Services;

/// <summary>启动期后台任务：内核检查、EasyTier 更新、日志转发。</summary>
public static class AppServices
{
    private static bool _warmed;

    public static async Task WarmupAsync(Window window)
    {
        if (_warmed) return;
        _warmed = true;

        // 应用配置里的代理。
        // 之前 Net.Http 的代理支持写好了却没有任何地方调用 SetProxy，
        // 等于设置里的代理选项是死代码。这里在一切网络请求之前统一应用。
        try
        {
            LLCL.Core.Net.Http.SetProxy(
                string.IsNullOrWhiteSpace(LauncherConfig.Current.ProxyUrl)
                    ? null
                    : LauncherConfig.Current.ProxyUrl);
        }
        catch (Exception ex)
        {
            Logger.Warn($"应用代理设置失败: {ex.Message}");
        }

        window.DispatcherQueue.TryEnqueue(() =>
        {
            Logger.OnLog += line => { try { MainWindow.Instance?.SetStatus(line.Length > 120 ? line[..120] : line); } catch { } };

            // 预热：后台扫描 Java，避免设置页首次打开时卡顿
            _ = Task.Run(() => JavaScanner.ScanAsync());
        });

        // EasyTier 内核检查与自动更新（不阻塞界面）
        _ = Task.Run(async () =>
        {
            try
            {
                // 先把上次异常退出遗留的内核清掉：
                // 残留进程会占用网络名，让本次加入房间变成「幽灵成员」。
                EasyTierCore.CleanupOrphanProcesses();

                var version = await LinkService.Instance.PrepareAsync().ConfigureAwait(false);
                if (version is not null)
                    Logger.Info($"联机内核已就绪: EasyTier {version}");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "联机内核初始化失败");
            }
        });

        // 启动时检查启动器更新（后台，不打扰首屏）
        if (LauncherConfig.Current.AutoCheckUpdate)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    // 稍等一会再查，避免和内核下载抢带宽
                    await Task.Delay(TimeSpan.FromSeconds(8)).ConfigureAwait(false);

                    var result = await LLCL.Core.Update.UpdateService.CheckAsync().ConfigureAwait(false);
                    if (result.HasUpdate)
                        Logger.Info($"发现新版本 {result.LatestTag}（当前 {LauncherInfo.Version}）");
                }
                catch (Exception ex)
                {
                    Logger.Debug($"自动检查更新失败: {ex.Message}");
                }
            });
        }
    }
}


