using System.Security.Cryptography;
using System.Text;

namespace LLCL.Core.Minecraft;

/// <summary>离线账号：UUID 由名字离线生成（与原版一致）。</summary>
public sealed class OfflineAccount
{
    public string Name { get; init; } = "Player";
    public string Uuid { get; init; } = string.Empty;
    public string AccessToken { get; init; } = "0";

    public static OfflineAccount Create(string name)
    {
        var clean = string.IsNullOrWhiteSpace(name) ? "Player" : name.Trim();
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + clean));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        var uuid = $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
        return new OfflineAccount { Name = clean, Uuid = uuid, AccessToken = "0" };
    }

    public static string UuidToUndashed(string uuid) => uuid.Replace("-", string.Empty);
}

/// <summary>启动账号信息（统一模型）。</summary>
public sealed record LaunchAccount(string Name, string Uuid, string AccessToken, string Type)
{
    public bool IsMicrosoft => Type == "microsoft";
    public string UuidUndashed => Uuid.Replace("-", string.Empty);

    /// <summary>
    /// 微软账号的 XUID。Realms 与部分正版服务器靠它识别玩家，
    /// 为 null 时会尝试从访问令牌里解析。
    /// </summary>
    public string? Xuid { get; init; }

    public static LaunchAccount Offline(string name)
    {
        var a = OfflineAccount.Create(name);
        return new LaunchAccount(a.Name, a.Uuid, a.AccessToken, "offline");
    }
}

/// <summary>
/// 直接按版本启动。没有“实例”抽象，版本目录即游戏运行目录。
/// </summary>
public sealed class GameLauncher
{
    public sealed class LaunchOptions
    {
        public LaunchAccount Account { get; set; } = LaunchAccount.Offline("Player");
        public string JavaPath { get; set; } = string.Empty;
        public int MaxMemoryMb { get; set; }
        public int MinMemoryMb { get; set; } = 512;
        public string[] ExtraJvmArgs { get; set; } = [];
        public string[] ExtraGameArgs { get; set; } = [];
        public bool Fullscreen { get; set; }
        public int Width { get; set; } = 854;
        public int Height { get; set; } = 480;
        public string? ServerHost { get; set; }
        public int? ServerPort { get; set; }

        /// <summary>
        /// 第三方验证服务器地址。设置后会在启动参数中注入 authlib-injector，
        /// 让游戏使用该站的验证与皮肤。
        /// </summary>
        public string? AuthServerUrl { get; set; }

        /// <summary>
        /// 已准备好的 authlib-injector jar 路径。
        /// 由调用方在后台通过 AuthlibInjector.EnsureAsync 提前获取。
        /// </summary>
        public string? AuthlibInjectorPath { get; set; }
    }

    /// <summary>启动指定版本，返回 Java 进程。</summary>
    public static Task<System.Diagnostics.Process> LaunchAsync(string versionId, string gameDir,
        LaunchOptions options, CancellationToken ct = default)
    {
        var version = VersionLoader.Load(versionId);
        Directory.CreateDirectory(gameDir);

        var javaExe = options.JavaPath;
        if (string.IsNullOrWhiteSpace(javaExe) || !File.Exists(javaExe))
            throw new InvalidOperationException("未找到可用的 Java 运行时，请在设置中指定 Java 路径");

        // 继承链顶层版本决定 jar 与 natives 位置
        var rootId = versionId;
        var cursor = version;
        while (!string.IsNullOrEmpty(cursor.InheritsFrom))
        {
            rootId = cursor.InheritsFrom;
            cursor = VersionLoader.Load(rootId);
        }

        var assetIndexId = version.AssetIndex?.Id ?? version.Assets;
        AssetManager.CreateVirtualAssets(assetIndexId, gameDir, ct);

        var placeholder = BuildPlaceholders(versionId, gameDir, options, rootId, assetIndexId);

        var args = new List<string> { "-XX:+UnlockExperimentalVMOptions" };
        if (options.MaxMemoryMb > 0) args.Add($"-Xmx{options.MaxMemoryMb}m");
        // 用户设置的“最小内存”应映射到初始堆 -Xms。
        // 之前误写成 -Xmn（新生代大小），语义完全不同：
        // 设成最小内存只是一个偏小的新生代，设得和最大内存一样则挤压老年代。
        args.Add($"-Xms{Math.Max(128, options.MinMemoryMb)}m");
        args.Add("-Dfile.encoding=UTF-8");
        args.Add($"-Djava.library.path={Path.Combine(Paths.VersionsDir, rootId, "natives")}");
        args.Add("-Dminecraft.launcher.brand=LLCL");
        args.Add("-Dminecraft.launcher.version=3.0");

        // 版本自带的 jvm 参数通常已经包含 -cp 与 classpath，
        // 此时手动再加一次会导致命令行出现两个 -cp，游戏可能读到错误的那个。
        var hasClasspathInArguments =
            version.Arguments?.Jvm.Any(o => o is string s &&
                (s == "-cp" || s == "--class-path")) ?? false;

        if (!hasClasspathInArguments)
        {
            args.Add("-cp");
            args.Add(placeholder["classpath"]);
        }

        if (version.Arguments is not null)
        {
            foreach (var raw in ArgumentEvaluator.Flatten(version.Arguments.Jvm))
            {
                var value = ArgumentEvaluator.Substitute(raw, placeholder);
                if (value.Contains("${", StringComparison.Ordinal)) continue;
                args.Add(value);
            }
        }

        foreach (var extra in options.ExtraJvmArgs)
            if (!string.IsNullOrWhiteSpace(extra)) args.Add(extra);

        // 第三方验证服务器：注入 authlib-injector，
        // 让游戏向该站验证并加载其皮肤。必须在主类之前作为 JVM 参数。
        // jar 路径由调用方在后台预先准备好（见 AuthlibInjector.EnsureAsync），
        // 此处不再做任何下载，避免阻塞界面。
        if (!string.IsNullOrWhiteSpace(options.AuthlibInjectorPath))
        {
            args.Add($"-javaagent:{options.AuthlibInjectorPath}={options.AuthServerUrl}");
            Logger.Info($"已注入 authlib-injector：{options.AuthServerUrl}");
        }
        else if (!string.IsNullOrWhiteSpace(options.AuthServerUrl))
        {
            Logger.Warn("未提供 authlib-injector，第三方皮肤可能不生效");
        }

        args.Add(version.MainClass);

        if (version.Arguments is not null && version.Arguments.Game.Count > 0)
        {
            foreach (var raw in ArgumentEvaluator.Flatten(version.Arguments.Game))
            {
                var value = ArgumentEvaluator.Substitute(raw, placeholder);
                if (value.Contains("${", StringComparison.Ordinal)) continue;
                args.Add(value);
            }
        }
        else if (!string.IsNullOrEmpty(version.MinecraftArguments))
        {
            // 老版本用单个字符串存参数。按空格裸拆会把带空格的值拆断，
            // 例如玩家名含空格时 --username 后面会被拆成两段。
            // 这里按「空格分隔、双引号可包裹整段」的规则解析，
            // 再对每个 token 做占位符替换。
            foreach (var part in SplitArguments(version.MinecraftArguments))
                args.Add(ArgumentEvaluator.Substitute(part, placeholder));
        }

        if (options.Fullscreen) args.Add("--fullscreen");
        else
        {
            args.Add("--width");
            args.Add(options.Width.ToString());
            args.Add("--height");
            args.Add(options.Height.ToString());
        }

        if (options.ServerHost is not null && options.ServerPort is not null)
        {
            args.Add("--server");
            args.Add(options.ServerHost);
            args.Add("--port");
            args.Add(options.ServerPort.Value.ToString());
        }

        foreach (var extra in options.ExtraGameArgs)
            if (!string.IsNullOrWhiteSpace(extra)) args.Add(extra);

        Logger.Info($"启动版本 {versionId}，Java: {javaExe}");

        // 参数里有 --accessToken / --uuid / --clientId，是明文凭据。
        // 日志会落盘并保留 7 天，导出诊断包时也会带上，记录前必须脱敏。
        Logger.Info("参数: " + Diagnostics.DiagnosticsExporter.Redact(string.Join(" ", args)));

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = javaExe,
            WorkingDirectory = gameDir,
            Arguments = EscapeArguments(args),
            UseShellExecute = false,
            CreateNoWindow = false
        };

        var process = System.Diagnostics.Process.Start(psi)
                      ?? throw new InvalidOperationException("无法启动 Java 进程");

        return Task.FromResult(process);
    }

    /// <summary>
    /// 版本的游戏运行目录。判定逻辑见 <see cref="VersionIsolation" />：
    /// 手动设置优先 → 已有 mods/saves 自动开启 → 全局方案。
    /// </summary>
    public static string GetGameDir(string versionId) => VersionIsolation.GetGameDir(versionId);

    /// <summary>显式指定是否隔离（供需要绕过判定的调用点使用）。</summary>
    public static string GetGameDir(string versionId, bool isolated)
        => isolated
            ? Path.Combine(Paths.VersionsDir, versionId)
            : Paths.MinecraftDir;

    private static Dictionary<string, string> BuildPlaceholders(string versionId, string gameDir,
        LaunchOptions options, string rootId, string assetIndexId)
    {
        // XUID 是正版身份的组成部分，Realms 与部分正版服务器据此识别玩家。
        // 之前写死成 0，游戏会认为账号没有 XUID，导致 Realms 无法加载。
        // 优先用登录时解析并保存的值，老账号没有记录时再从令牌现解一次。
        var xuid = options.Account.Xuid
                   ?? Account.MicrosoftAuth.TryReadXuid(options.Account.AccessToken)
                   ?? "0";

        // 版本的发布类型应该反映真实值（release / snapshot / old_beta 等）。
        // 一律写死成 release 会让快照版在游戏里被当成正式版，
        // 部分按版本类型做兼容判断的模组会因此走错分支。
        var versionType = "release";
        try
        {
            var loaded = VersionLoader.Load(versionId);
            if (!string.IsNullOrWhiteSpace(loaded.Type)) versionType = loaded.Type;
        }
        catch
        {
            // 读不到就用默认值，不影响启动
        }

        // 收集 classpath 里缺失的库，供上层决定是否提示修复
        var missingLibraries = new List<string>();

        var placeholders = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = options.Account.Name,
            ["auth_uuid"] = options.Account.UuidUndashed,
            ["auth_access_token"] = options.Account.AccessToken,
            ["auth_session"] = $"token:{options.Account.AccessToken}:{options.Account.UuidUndashed}",
            ["user_type"] = options.Account.IsMicrosoft ? "msa" : "legacy",
            ["user_properties"] = "{}",
            ["game_directory"] = gameDir,
            ["assets_root"] = Paths.AssetsDir,
            ["assets_index_name"] = assetIndexId,
            ["version_name"] = versionId,
            ["version_type"] = versionType,
            ["game_assets"] = Path.Combine(Paths.AssetsDir, "virtual", "legacy"),
            ["natives_directory"] = Path.Combine(Paths.VersionsDir, rootId, "natives"),
            ["launcher_name"] = "LLCL",
            ["launcher_version"] = "3.0",
            // 缺库不再静默剔除，收集起来交给上层提示修复
            ["classpath"] = BuildClassPath(LoadChain(versionId), missingLibraries),
            ["library_directory"] = Paths.LibrariesDir,
            // Windows 的 classpath 分隔符必须是分号。
            // 用 Path.DirectorySeparatorChar 会得到反斜杠，一旦某个版本真的用到
            // classpath_separator 占位符，拼出来的 classpath 会整段失效。
            ["library_directory_separator"] = ";",
            ["classpath_separator"] = ";",
            ["primary_jar"] = Path.Combine(Paths.VersionsDir, rootId, rootId + ".jar"),
            ["clientid"] = "LLCL",
            ["auth_xuid"] = xuid,
            ["resolution_width"] = options.Width.ToString(),
            ["resolution_height"] = options.Height.ToString()
        };

        if (missingLibraries.Count > 0)
        {
            LastMissingLibraries = missingLibraries;
            Logger.Warn($"classpath 中有 {missingLibraries.Count} 个库缺失：" +
                        string.Join(", ", missingLibraries.Take(5)) +
                        (missingLibraries.Count > 5 ? " …" : string.Empty));
        }
        else
        {
            LastMissingLibraries = [];
        }

        return placeholders;
    }

    /// <summary>
    /// 上一次组装启动参数时缺失的库（相对路径）。
    /// 用来在启动前提示用户「检测到 N 个文件缺失，是否修复」，
    /// 而不是静默剔除后等游戏崩在 NoClassDefFoundError。
    /// </summary>
    public static List<string> LastMissingLibraries { get; private set; } = [];

    private static List<VersionJson> LoadChain(string versionId)
    {
        var chain = new List<VersionJson>();
        var current = VersionLoader.Load(versionId);
        while (true)
        {
            chain.Add(current);
            if (string.IsNullOrEmpty(current.InheritsFrom)) break;
            try
            {
                current = VersionLoader.Load(current.InheritsFrom);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"加载父版本失败: {current.InheritsFrom}");
                break;
            }
        }

        return chain;
    }

    private static string BuildClassPath(List<VersionJson> chain, List<string> missingLibraries)
    {
        var entries = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rootId = chain[^1].Id;

        var jar = Path.Combine(Paths.VersionsDir, rootId, rootId + ".jar");
        if (!File.Exists(jar))
        {
            var alt = Path.Combine(Paths.VersionsDir, rootId, "client.jar");
            if (File.Exists(alt)) jar = alt;
        }

        if (File.Exists(jar)) entries.Add(jar);

        foreach (var version in chain)
        {
            foreach (var lib in version.Libraries)
            {
                if (!RuleEvaluator.IsAllowed(lib.Rules)) continue;
                if (lib.Natives is not null && lib.Natives.Count > 0) continue;

                var path = lib.Downloads?.Artifact?.Path ?? lib.Coordinate?.ToPath();
                if (path is null) continue;

                var full = Path.Combine(Paths.LibrariesDir, path);

                // 缺文件不能再静默跳过：缺库会导致 NoClassDefFoundError，
                // 而用户完全看不出原因。这里记下来，由上层决定是否提示修复。
                if (!File.Exists(full))
                {
                    missingLibraries.Add(path);
                    continue;
                }

                // 按「库坐标」去重，不能按文件名。
                // 不同 group 下完全可能同名（例如两个库都叫 core-1.0.jar），
                // 按文件名去重会把后一个误删，启动时报 NoSuchMethodError。
                if (!seen.Add(lib.Coordinate?.ToString() ?? path)) continue;
                entries.Add(full);
            }
        }

        return string.Join(Path.PathSeparator, entries);
    }

    private static string EscapeArguments(IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        foreach (var arg in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (arg.Length == 0)
            {
                sb.Append("\"\"");
                continue;
            }

            if (!arg.Any(c => c is ' ' or '\t' or '"'))
            {
                sb.Append(arg);
                continue;
            }

            sb.Append('"');
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                if (c == '"') sb.Append('\\', backslashes * 2 + 1);
                else sb.Append('\\', backslashes);

                sb.Append(c);
                backslashes = 0;
            }

            sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }

        return sb.ToString();
    }

    /// <summary>
    /// 按「空格分隔、双引号包裹整段」的规则拆分老版参数串。
    /// 引号内的空格不拆，引号本身不保留。
    /// </summary>
    private static List<string> SplitArguments(string input)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        foreach (var c in input)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
