using System.IO.Compression;

namespace LLCL.Core.Minecraft;

/// <summary>
/// 原版游戏安装：版本 JSON、客户端 jar、libraries、assets 与 natives。
/// </summary>
public static class VanillaInstaller
{
    public sealed class InstallResult
    {
        public int TotalFiles { get; set; }
        public int DownloadedFiles { get; set; }
        public long TotalBytes { get; set; }
    }

    /// <summary>
    /// 安装（或补全）指定原版版本。已存在的正确文件会跳过。
    /// </summary>
    public static async Task<InstallResult> InstallAsync(string versionId, string versionsRoot,
        IProgress<(string step, double ratio)>? progress = null, CancellationToken ct = default)
    {
        var result = new InstallResult();

        Directory.CreateDirectory(versionsRoot);

        // 1. 取版本 JSON（若本地不存在则从清单 / 镜像获取）
        var jsonPath = Path.Combine(versionsRoot, versionId, versionId + ".json");
        if (!File.Exists(jsonPath))
        {
            progress?.Report(("获取版本信息", 0.05));
            await _DownloadVersionJsonAsync(versionId, jsonPath, ct).ConfigureAwait(false);
        }

        var version = VersionLoader.Load(versionId, versionsRoot);

        // 2. 客户端 jar
        // 注意：加载器版本（Forge/Fabric 等）通过 inheritsFrom 继承原版的 Downloads.Client，
        // 此时原版 jar 必须落在「继承链根版本」的目录里，而不是加载器版本目录，
        // 否则同一个 jar 会在两个版本目录各下一份。
        var items = new List<Net.DownloadItem>();

        progress?.Report(("解析文件列表", 0.15));
        await _CollectFilesAsync(version, versionsRoot, items, ct).ConfigureAwait(false);

        result.TotalFiles = items.Count;
        result.TotalBytes = items.Sum(i => i.Size);

        progress?.Report(($"下载 {items.Count} 个文件", 0.2));
        Logger.Info($"原版 {versionId}：需要下载 {items.Count} 个文件，共 "
                    + Net.DownloadTask.FormatSize(result.TotalBytes));

        var downloader = new Net.FileDownloader();
        var lastLog = 0L;
        downloader.Progress += (_, e) =>
        {
            var ratio = e.TotalBytes > 0 ? (double)e.DownloadedBytes / e.TotalBytes : 0.0;
            progress?.Report(($"下载 {e.CompletedFiles}/{e.TotalFiles} 个文件", 0.2 + ratio * 0.75));

            // 每 10 秒记一次，方便事后确认究竟停在哪一步
            var now = Environment.TickCount64;
            if (now - lastLog < 10_000) return;
            lastLog = now;
            Logger.Info($"原版 {versionId}：文件 {e.CompletedFiles}/{e.TotalFiles}，"
                        + $"{Net.DownloadTask.FormatSize(e.DownloadedBytes)}"
                        + $"/{Net.DownloadTask.FormatSize(e.TotalBytes)}");
        };

        await downloader.DownloadAllAsync(items, ct).ConfigureAwait(false);
        Logger.Info($"原版 {versionId}：文件下载完成");

        result.DownloadedFiles = items.Count;

        // 3. 解压 natives
        progress?.Report(("解压本地库", 0.97));
        await ExtractNativesAsync(version, versionsRoot, ct).ConfigureAwait(false);

        progress?.Report(("安装完成", 1.0));
        return result;
    }

    private static async Task _DownloadVersionJsonAsync(string versionId, string jsonPath, CancellationToken ct)
    {
        var manifest = await VersionManifestService.GetManifestAsync(false, ct).ConfigureAwait(false);
        var summary = manifest.Versions.FirstOrDefault(v => v.Id == versionId);
        if (summary is not null)
        {
            try
            {
                var json = await Net.Http.GetStringAsync(summary.Url, 2, ct).ConfigureAwait(false);
                Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
                File.WriteAllText(jsonPath, json);
                return;
            }
            catch (Exception ex)
            {
                Logger.Warn($"获取版本 JSON 失败，尝试镜像: {ex.Message}");
            }
        }

        // 镜像兜底
        foreach (var url in new[]
                 {
                     $"https://bmclapi2.bangbang93.com/version/{versionId}/{versionId}.json",
                     $"https://launchermeta.mojang.com/mc/game/version_manifest_v2.json"
                 })
        {
            try
            {
                if (url.EndsWith("version_manifest_v2.json", StringComparison.Ordinal)) continue;
                var json = await Net.Http.GetStringAsync(url, 1, ct).ConfigureAwait(false);
                Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
                File.WriteAllText(jsonPath, json);
                return;
            }
            catch (Exception ex)
            {
                Logger.Warn($"镜像获取版本 JSON 失败 {url}: {ex.Message}");
            }
        }

        throw new FileNotFoundException($"无法获取版本 {versionId} 的 JSON");
    }

    /// <summary>
    /// 解析继承链的根版本 ID（原版版本）。
    /// 加载器版本（Forge/Fabric 等）通过 inheritsFrom 指向原版，
    /// 根版本才是 jar 与 natives 的归属目录。
    /// </summary>
    private static string ResolveRootVersionId(VersionJson version, string versionsRoot)
    {
        var current = version;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.Id };

        while (!string.IsNullOrEmpty(current.InheritsFrom))
        {
            if (!seen.Add(current.InheritsFrom)) break;

            try
            {
                // 必须传 versionsRoot：用户把游戏目录改到别处时，
                // 不传就会去默认目录找父版本，找不到 → 抛异常 → 继承链在这里断掉，
                // 根版本被误判成加载器版本，jar 与 natives 就落到错误的目录。
                current = VersionLoader.Load(current.InheritsFrom, versionsRoot);
            }
            catch (Exception ex)
            {
                Logger.Warn($"解析继承链失败，停在 {current.Id}: {ex.Message}");
                break;
            }
        }

        return current.Id;
    }
    /// <summary>校验已存在的资源索引是否符合期望的 SHA1。</summary>
    private static async Task<bool> IsIndexValidAsync(string indexPath, string? expectedSha1,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(expectedSha1)) return true;

        try
        {
            await using var stream = File.OpenRead(indexPath);
            var hash = await System.Security.Cryptography.SHA1.HashDataAsync(stream, ct)
                .ConfigureAwait(false);
            return string.Equals(Convert.ToHexString(hash).ToLowerInvariant(),
                expectedSha1.ToLowerInvariant(), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>同步下载单个文件（用于必须先就绪的索引类文件）。</summary>
    private static async Task _DownloadSingleAsync(Net.DownloadItem item, CancellationToken ct)
    {
        var downloader = new Net.FileDownloader();
        await downloader.DownloadAllAsync([item], ct).ConfigureAwait(false);
    }
    /// <summary>收集需要下载的全部文件（客户端 jar、库、资源、资源索引、日志配置）。</summary>
    public static async Task _CollectFilesAsync(VersionJson version, string versionsRoot,
        List<Net.DownloadItem> items, CancellationToken ct)
    {
        var add = (Net.DownloadItem item) =>
        {
            if (!items.Any(i => i.TargetPath.Equals(item.TargetPath, StringComparison.OrdinalIgnoreCase)))
                items.Add(item);
        };

        // 客户端 jar
        // 加载器版本的 Downloads.Client 继承自原版，jar 应写入继承链根版本目录，
        // 与 GameLauncher 的 classpath 解析保持一致，避免重复落盘。
        var clientArtifact = version.Downloads?.Client;
        if (clientArtifact is not null && !string.IsNullOrEmpty(clientArtifact.Url))
        {
            var rootId = ResolveRootVersionId(version, versionsRoot);
            var target = Path.Combine(versionsRoot, rootId, rootId + ".jar");
            add(new Net.DownloadItem
            {
                Url = clientArtifact.Url,
                TargetPath = target,
                Sha1 = clientArtifact.Sha1,
                Size = clientArtifact.Size
            });
        }

        // 库文件
        foreach (var lib in version.Libraries)
        {
            if (!RuleEvaluator.IsAllowed(lib.Rules)) continue;

            var coordinate = lib.Coordinate;
            if (coordinate is null) continue;

            // natives：解压到版本目录，下载的是 classifier jar
            var nativeClassifier = lib.Natives?.GetValueOrDefault("windows");
            if (!string.IsNullOrEmpty(nativeClassifier))
            {
                nativeClassifier = nativeClassifier.Replace("${arch}", _NativeArch, StringComparison.Ordinal);
                var nativeArtifact = lib.Downloads?.Classifiers?.GetValueOrDefault(nativeClassifier);
                if (nativeArtifact is not null && !string.IsNullOrEmpty(nativeArtifact.Path))
                {
                    add(new Net.DownloadItem
                    {
                        Url = nativeArtifact.Url,
                        // 必须用 nativeArtifact.Path：它带 -natives-windows 这类 classifier 后缀。
                        // 之前用的是不带 classifier 的 coordinate.ToPath()，文件存到了别处，
                        // 后面按 Path 找 native jar 就找不到，解压不出 dll。
                        TargetPath = Path.Combine(Paths.LibrariesDir, nativeArtifact.Path),
                        Sha1 = nativeArtifact.Sha1,
                        Size = nativeArtifact.Size
                    });
                }

                continue;
            }

            var artifact = lib.Downloads?.Artifact;
            if (artifact is not null)
            {
                add(new Net.DownloadItem
                {
                    Url = artifact.Url,
                    TargetPath = Path.Combine(Paths.LibrariesDir, artifact.Path ?? coordinate.ToPath()),
                    Sha1 = artifact.Sha1,
                    Size = artifact.Size
                });
            }
            else
            {
                // 部分库（如某些 Forge 库）只给 Maven 坐标，没有 downloads 字段
                var path = coordinate.ToPath();
                add(new Net.DownloadItem
                {
                    Url = Net.DownloadMirror.MapUrl($"{lib.Url?.TrimEnd('/') ?? "https://libraries.minecraft.net"}/{path}"),
                    TargetPath = Path.Combine(Paths.LibrariesDir, path)
                });
            }
        }

        // 资源索引与资源对象
        if (version.AssetIndex is not null)
        {
            var indexId = version.AssetIndex.Id;
            var indexPath = Path.Combine(Paths.AssetsDir, "indexes", indexId + ".json");

            var indexItem = new Net.DownloadItem
            {
                Url = version.AssetIndex.Url,
                TargetPath = indexPath,
                Sha1 = version.AssetIndex.Sha1,
                Size = version.AssetIndex.Size
            };

            // 索引必须先在本地就绪，才能枚举其声明的资源对象。
            // 关键：同一批次内索引只是被"加入队列"，此时文件还不存在，
            // 因此必须单独同步下载索引，否则资源对象一个都进不了队列，
            // 导致游戏启动时报 NoSuchFileException。
            if (!File.Exists(indexPath) || !await IsIndexValidAsync(indexPath, version.AssetIndex.Sha1, ct)
                    .ConfigureAwait(false))
            {
                Logger.Info($"先下载资源索引 {indexId}");
                await _DownloadSingleAsync(indexItem, ct).ConfigureAwait(false);
            }
            else
            {
                // 索引已存在且有效，无需重复下载
                Logger.Debug($"资源索引已就绪: {indexId}");
            }

            if (File.Exists(indexPath))
            {
                var objects = AssetManager.ReadIndex(indexPath);
                foreach (var (name, obj) in objects)
                {
                    var hash = obj.Hash;
                    var prefix = hash[..2];
                    add(new Net.DownloadItem
                    {
                        Url = $"https://resources.download.minecraft.net/{prefix}/{hash}",
                        TargetPath = Path.Combine(Paths.AssetsDir, "objects", prefix, hash),
                        Sha1 = hash,
                        Size = obj.Size
                    });
                }

                Logger.Info($"资源索引 {indexId} 声明 {objects.Count()} 个对象");
            }
            else
            {
                Logger.Error($"资源索引下载失败，资源文件无法枚举: {indexPath}");
            }
        }

        // 日志配置（log4j 等）
        if (version.Logging?.Client is not null)
        {
            var logFile = version.Logging.Client.File;
            add(new Net.DownloadItem
            {
                Url = logFile.Url,
                TargetPath = Path.Combine(Paths.AssetsDir, "log_configs", Path.GetFileName(new Uri(logFile.Url).LocalPath)),
                Sha1 = logFile.Sha1,
                Size = logFile.Size
            });
        }
    }

    private static readonly string _NativeArch =
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture
            is System.Runtime.InteropServices.Architecture.X86 ? "32" : "64";

    /// <summary>将 natives 包解压到版本目录。</summary>
    public static async Task ExtractNativesAsync(VersionJson version, string versionsRoot, CancellationToken ct)
    {
        // 与 jar 同理：natives 归属继承链根版本，避免加载器版本重复解压一份
        var rootId = ResolveRootVersionId(version, versionsRoot);
        var nativeDir = Path.Combine(versionsRoot, rootId, "natives");
        Directory.CreateDirectory(nativeDir);

        foreach (var lib in version.Libraries)
        {
            if (!RuleEvaluator.IsAllowed(lib.Rules)) continue;
            var classifier = lib.Natives?.GetValueOrDefault("windows");
            if (classifier is null) continue;

            classifier = classifier.Replace("${arch}", _NativeArch, StringComparison.Ordinal);
            var artifact = lib.Downloads?.Classifiers?.GetValueOrDefault(classifier);
            if (artifact?.Path is null) continue;

            var jarPath = Path.Combine(Paths.LibrariesDir, artifact.Path);
            if (!File.Exists(jarPath)) continue;

            try
            {
                using var zip = ZipFile.OpenRead(jarPath);
                foreach (var entry in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = entry.FullName.Replace('/', '\\');

                    // 按 extract.exclude 跳过
                    if (lib.Extract?.Exclude is not null &&
                        lib.Extract.Exclude.Any(ex => name.EndsWith(ex, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var target = Path.Combine(nativeDir, Path.GetFileName(name));
                    if (File.Exists(target) && new FileInfo(target).Length == entry.Length) continue;

                    entry.ExtractToFile(target, true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"解压 natives 失败 {jarPath}: {ex.Message}");
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }
}






