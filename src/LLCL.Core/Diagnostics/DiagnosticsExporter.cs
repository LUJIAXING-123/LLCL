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
    /// <summary>日志里出现这些键名时，值一律替换成 ***。</summary>
    private static readonly string[] SecretKeys =
    [
        "access_token", "accessToken", "refresh_token", "refreshToken",
        "AccessToken", "RefreshToken", "ClientToken", "password", "Password",
        "Authorization", "Bearer"
    ];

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

            var files = Directory.GetFiles(Paths.LogDir, "*.log")
                .OrderByDescending(File.GetLastWriteTime)
                .Take(3);

            foreach (var file in files)
            {
                var content = SafeRead(file);
                AddText(zip, $"{prefix}/{Path.GetFileName(file)}", Redact(content));
            }
        }
        catch (Exception ex)
        {
            AddText(zip, $"{prefix}/error.txt", "读取日志失败：" + ex.Message);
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
    /// 把敏感值替换掉。匹配形如 <c>"access_token":"xxx"</c> 或 <c>access_token=xxx</c> 的片段，
    /// 只保留键名，值统一成 ***。
    /// </summary>
    public static string Redact(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var result = text;

        foreach (var key in SecretKeys)
        {
            // JSON 形式："key" : "value"
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                $"(\"{System.Text.RegularExpressions.Regex.Escape(key)}\"\\s*:\\s*\")[^\"]*(\")",
                "$1***$2",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // 查询串或表单形式：key=value
            result = System.Text.RegularExpressions.Regex.Replace(
                result,
                $"({System.Text.RegularExpressions.Regex.Escape(key)}=)[^&\\s;,\"]*",
                "$1***",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        // JWT 本体：三段 base64 用点连接，出现即替换，避免日志里的令牌泄漏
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
