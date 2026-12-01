using System.IO.Compression;
using System.Text;

namespace LLCL.Core.Diagnostics;

/// <summary>
/// 导出诊断包：把日志、配置（脱敏）与环境信息打包成一个 zip，便于排查问题。
///
/// <para>
/// 关键点是<b>脱敏</b>：访问令牌、刷新令牌与第三方站点密码绝不能进包，
/// 否则用户把压缩包发到群里就等于泄露账号。
/// </para>
/// </summary>
public static class DiagnosticsExporter
{
    /// <summary>
    /// 生成诊断包，返回文件路径。
    /// </summary>
    public static string Export(string? destinationFolder = null)
    {
        var folder = destinationFolder
                     ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

        Directory.CreateDirectory(folder);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var path = Path.Combine(folder, $"LLCL-诊断-{stamp}.zip");

        if (File.Exists(path)) File.Delete(path);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        // 1) 运行信息
        AddText(zip, "info.txt", BuildInfoText());

        // 2) 日志（最近 3 天，脱敏后打包）
        AddLogs(zip, "logs");

        // 3) 配置：只带上非敏感的键
        AddConfigs(zip, "config");

        // 4) 已安装版本清单
        AddText(zip, "versions.txt", BuildVersionListText());

        return path;
    }

    private static string BuildInfoText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"启动器版本：{LauncherInfo.Version}");
        sb.AppendLine($"阶段：{LauncherInfo.StageDisplay}");
        sb.AppendLine($"构建时间：{LauncherInfo.BuildTime:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"操作系统：{Environment.OSVersion}");
        sb.AppendLine($".NET：{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"架构：{System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"处理器数：{Environment.ProcessorCount}");
        sb.AppendLine($"游戏目录：{Paths.MinecraftDir}");
        sb.AppendLine($"数据目录：{Paths.DataRoot}");
        sb.AppendLine($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine();

        try
        {
            var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            sb.AppendLine($"可用内存：{total / 1024 / 1024} MB");
        }
        catch
        {
            // 拿不到就算了
        }

        return sb.ToString();
    }

    private static string BuildVersionListText()
    {
        var sb = new StringBuilder();

        try
        {
            foreach (var entry in Minecraft.VersionManager.ScanAll())
            {
                sb.AppendLine($"{entry.Id}\t{entry.Loader}\t{entry.LoaderVersion}\t" +
                              $"{(entry.IsBroken ? "损坏：" + entry.BrokenReason : "正常")}");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine("读取版本列表失败：" + ex.Message);
        }

        return sb.ToString();
    }

    private static void AddLogs(ZipArchive zip, string prefix)
    {
        try
        {
            if (!Directory.Exists(Paths.LogDir)) return;

            // 按「最近 3 天」而不是「最近 3 个文件」选取：
            // 日志现在会按大小分段（LLCL-日期.N.log），按文件数取很容易
            // 只拿到同一天的好几段，把前天的关键日志漏掉。
            var cutoff = DateTime.Now.AddDays(-3);

            var files = Directory.GetFiles(Paths.LogDir, "*.log")
                .Select(f => (Path: f, Time: File.GetLastWriteTime(f)))
                .Where(f => f.Time >= cutoff)
                .OrderByDescending(f => f.Time)
                .ToList();

            if (files.Count == 0)
            {
                // 一条都没有时至少带上最新的一份，便于排查刚启动就出问题的情况
                files = Directory.GetFiles(Paths.LogDir, "*.log")
                    .Select(f => (Path: f, Time: File.GetLastWriteTime(f)))
                    .OrderByDescending(f => f.Time)
                    .Take(1)
                    .ToList();
            }

            foreach (var (path, _) in files)
                AddStreamedText(zip, $"{prefix}/{Path.GetFileName(path)}", path);
        }
        catch (Exception ex)
        {
            AddText(zip, $"{prefix}/error.txt", "读取日志失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 逐行读取文件、脱敏后写入 zip，避免把整个日志读进内存。
    /// <para>
    /// 之前是 ReadToEnd() 再整体跑一遍正则：几个 MB 的日志会让
    /// 峰值内存翻好几倍，而且 <see cref="Redact"/> 内部还要多次遍历。
    /// 逐行处理后内存只与单行长度有关。
    /// </para>
    /// </summary>
    private static void AddStreamedText(ZipArchive zip, string entryName, string sourcePath)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);

        using var output = entry.Open();
        using var writer = new StreamWriter(output, new UTF8Encoding(false));

        try
        {
            // 日志可能正被写入，允许共享读
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(input, Encoding.UTF8);

            while (reader.ReadLine() is { } line)
            {
                writer.WriteLine(Redact(line));
            }
        }
        catch (Exception ex)
        {
            writer.WriteLine($"读取失败：{ex.Message}");
        }
    }

    private static void AddConfigs(ZipArchive zip, string prefix)
    {
        try
        {
            var files = new[]
            {
                Path.Combine(Paths.DataRoot, "llcl.json"),
                Path.Combine(Paths.DataRoot, "accounts.json")
            };

            foreach (var file in files)
            {
                if (!File.Exists(file)) continue;

                var content = Redact(SafeRead(file));
                AddText(zip, $"{prefix}/{Path.GetFileName(file)}", content);
            }
        }
        catch (Exception ex)
        {
            AddText(zip, $"{prefix}/error.txt", "读取配置失败：" + ex.Message);
        }
    }

    private static string SafeRead(string path)
    {
        try
        {
            // 日志可能正被写入，允许共享读
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            return $"读取失败：{ex.Message}";
        }
    }

    /// <summary>
    /// 把敏感值替换掉，只保留键名，值统一成 ***。
    /// <para>
    /// 不用「精确键名列表」匹配：配置里实际存的是
    /// <c>microsoftAccessToken</c> / <c>microsoftRefreshToken</c> 这类带前缀的名字，
    /// 精确列表要么漏、要么得一直补。
    /// 这里改成「键名里含 token / password / secret 就算敏感」，
    /// 覆盖 access_token、AccessToken、microsoftRefreshToken、ClientToken、password 等。
    /// </para>
    /// <para>
    /// 微软的 refresh token 是不透明字符串，不是 JWT，JWT 那条正则兜不住它，
    /// 必须靠键名匹配。
    /// </para>
    /// </summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // 键名里含敏感词的 JSON 字符串值："任何含 token 的键" : "值"
        var result = System.Text.RegularExpressions.Regex.Replace(
            text,
            "(\"[A-Za-z0-9_\\-]*(?:token|password|secret)[A-Za-z0-9_\\-]*\"\\s*:\\s*\")[^\"]*(\")",
            "$1***$2",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 查询串或表单形式：key=value
        result = System.Text.RegularExpressions.Regex.Replace(
            result,
            "([A-Za-z0-9_\\-]*(?:token|password|secret)[A-Za-z0-9_\\-]*=)[^&\\s;,\"]*",
            "$1***",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // 命令行形式：--accessToken <值>，用空格分隔而不是等号。
        //
        // 这一条是必须的：MC 的启动参数就是这种形式，而微软的 accessToken 是 JWT、
        // 恰好被下面的 JWT 规则兜住，外置登录（authlib-injector）的 token 不是 JWT，
        // 之前原样落进日志，导出诊断包时也就原样带出去。
        // 除了 token，uuid / clientId 也一并遮掉——它们同样是账号凭据的一部分。
        result = System.Text.RegularExpressions.Regex.Replace(
            result,
            "(--(?:accessToken|uuid|clientId|userType|xuid|access_token|refresh_token)\\s+)(\"[^\"]*\"|'[^']*'|\\S+)",
            m => m.Groups[1].Value + "***",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // JWT 本体：三段 base64 用点连接，出现即替换（可能以其它键名或裸值出现）
        result = System.Text.RegularExpressions.Regex.Replace(
            result,
            "eyJ[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]{10,}\\.[A-Za-z0-9_-]{10,}",
            "***JWT***");

        return result;
    }

    private static void AddText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }
}
