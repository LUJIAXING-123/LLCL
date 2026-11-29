using System.Text.RegularExpressions;

namespace LLCL.Core.Minecraft;

/// <summary>Maven 坐标 group:artifact:version[:classifier][@ext]。</summary>
public sealed class MavenCoordinate
{
    public string Group { get; init; } = string.Empty;
    public string Artifact { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Classifier { get; init; } = string.Empty;
    public string Extension { get; init; } = "jar";

    public static MavenCoordinate Parse(string name)
    {
        var ext = "jar";
        var at = name.IndexOf('@');
        if (at >= 0)
        {
            ext = name[(at + 1)..];
            name = name[..at];
        }

        var parts = name.Split(':');
        if (parts.Length < 3) throw new FormatException($"无效的 Maven 坐标: {name}");

        return new MavenCoordinate
        {
            Group = parts[0],
            Artifact = parts[1],
            Version = parts[2],
            Classifier = parts.Length > 3 ? parts[3] : string.Empty,
            Extension = ext
        };
    }

    /// <summary>库文件相对路径，如 org/lwjgl/lwjgl/3.3.1/lwjgl-3.3.1.jar。</summary>
    public string ToPath()
    {
        var fileName = Classifier.Length > 0
            ? $"{Artifact}-{Version}-{Classifier}.{Extension}"
            : $"{Artifact}-{Version}.{Extension}";
        return $"{Group.Replace('.', '/')}/{Artifact}/{Version}/{fileName}";
    }

    public string ToUrl(string baseUrl = "https://libraries.minecraft.net")
        => $"{baseUrl.TrimEnd('/')}/{ToPath()}";

    public override string ToString() => $"{Group}:{Artifact}:{Version}" + (Classifier.Length > 0 ? $":{Classifier}" : string.Empty);
}

public static class RuleEvaluator
{
    private const string CurrentOsName = "windows";
    private static readonly string CurrentArch =
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture
            is System.Runtime.InteropServices.Architecture.X86 ? "x86"
            : System.Runtime.InteropServices.RuntimeInformation.OSArchitecture
                is System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

    /// <summary>
    /// 判断当前系统版本是否匹配规则里的 os.version。
    /// 官方写法是正则（例如 <c>"^10\\."</c>），按正则处理；
    /// 写成非法正则时退回「包含」判断，避免一个坏规则把整个启动搞崩。
    /// </summary>
    internal static bool MatchesOsVersion(string pattern)
    {
        var version = Environment.OSVersion.Version.ToString();

        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(version, pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(200));
        }
        catch
        {
            return version.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>评估规则列表是否允许该条目（默认不允许，当无规则时允许）。</summary>
    public static bool IsAllowed(List<Rule>? rules)
    {
        if (rules is null || rules.Count == 0) return true;

        var allowed = false;
        foreach (var rule in rules)
        {
            if (!Matches(rule)) continue;
            allowed = rule.Action.Equals("allow", StringComparison.OrdinalIgnoreCase);
        }

        return allowed;
    }

    private static bool Matches(Rule rule)
    {
        if (rule.Os is not null)
        {
            if (!string.IsNullOrEmpty(rule.Os.Name) && rule.Os.Name != CurrentOsName) return false;
            if (!string.IsNullOrEmpty(rule.Os.Arch) && rule.Os.Arch != CurrentArch) return false;

            // os.version 是正则，用于区分具体系统版本。
            // 之前解析了却不参与匹配，等于把所有带版本条件的规则当成无条件成立。
            if (!string.IsNullOrEmpty(rule.Os.Version) && !MatchesOsVersion(rule.Os.Version))
                return false;
        }

        if (rule.Features is not null)
        {
            foreach (var (key, value) in rule.Features)
            {
                var actual = key switch
                {
                    "has_custom_resolution" => false,
                    "is_demo_user" => false,
                    "has_quick_plays_support" => false,
                    "is_quick_play_singleplayer" => false,
                    "is_quick_play_multiplayer" => false,
                    "is_quick_play_realms" => false,
                    _ => false
                };
                if (actual != value) return false;
            }
        }

        return true;
    }
}

public static class ArgumentEvaluator
{
    private static readonly Regex ParamRegex = new(@"\$\{([^}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// 将参数条目（字符串或规则对象）展开为字符串列表。
    /// <para>
    /// 规则对象必须是 <see cref="System.Text.Json.Nodes.JsonObject"/>。
    /// 早前这里是 <c>Dictionary&lt;string, object?&gt;</c>，但 System.Text.Json
    /// 把 object 一律反序列化成 JsonElement，规则与 value 的类型判断全部失配，
    /// 结果所有带 rules 的参数（-Dos.name、加载器注入参数等）都被静默丢弃，
    /// 部分版本因此起不来。
    /// </para>
    /// </summary>
    public static List<string> Flatten(List<object>? entries)
    {
        var result = new List<string>();
        if (entries is null) return result;

        foreach (var entry in entries)
        {
            switch (entry)
            {
                case string s:
                    result.Add(s);
                    break;

                case System.Text.Json.Nodes.JsonObject obj:
                {
                    var rules = _ParseRules(obj);
                    if (rules is not null && !RuleEvaluator.IsAllowed(rules)) break;

                    var value = obj["value"];
                    switch (value)
                    {
                        case System.Text.Json.Nodes.JsonValue val
                            when val.GetValueKind() == System.Text.Json.JsonValueKind.String:
                            result.Add(val.GetValue<string>());
                            break;

                        case System.Text.Json.Nodes.JsonArray arr:
                            foreach (var item in arr)
                            {
                                if (item is System.Text.Json.Nodes.JsonValue v &&
                                    v.GetValueKind() == System.Text.Json.JsonValueKind.String)
                                    result.Add(v.GetValue<string>());
                            }
                            break;
                    }

                    break;
                }

                // 兼容旧形态：直接传入已构造好的字典
                case Dictionary<string, object?> dict:
                    result.AddRange(FlattenDictionary(dict));
                    break;
            }
        }

        return result;
    }

    private static List<string> FlattenDictionary(Dictionary<string, object?> dict)
    {
        var result = new List<string>();
        var value = dict.TryGetValue("value", out var v) ? v : null;

        switch (value)
        {
            case string single:
                result.Add(single);
                break;
            case List<object?> list:
                foreach (var item in list)
                    if (item is string str) result.Add(str);
                break;
        }

        return result;
    }

    /// <summary>从 JsonObject 解析 rules；没有 rules 字段时返回 null（表示无条件生效）。</summary>
    private static List<Rule>? _ParseRules(System.Text.Json.Nodes.JsonObject obj)
    {
        if (obj["rules"] is not System.Text.Json.Nodes.JsonArray list) return null;

        var rules = new List<Rule>();

        foreach (var item in list)
        {
            if (item is not System.Text.Json.Nodes.JsonObject rule) continue;

            var r = new Rule
            {
                Action = rule["action"] is System.Text.Json.Nodes.JsonValue a &&
                         a.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? a.GetValue<string>()
                    : "allow"
            };

            if (rule["os"] is System.Text.Json.Nodes.JsonObject os)
            {
                r.Os = new OsRule
                {
                    Name = ReadString(os["name"]),
                    Version = ReadString(os["version"]),
                    Arch = ReadString(os["arch"])
                };
            }

            if (rule["features"] is System.Text.Json.Nodes.JsonObject features)
            {
                var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in features)
                {
                    if (kv.Value is System.Text.Json.Nodes.JsonValue fv &&
                        fv.GetValueKind() is System.Text.Json.JsonValueKind.True
                            or System.Text.Json.JsonValueKind.False)
                        map[kv.Key] = fv.GetValue<bool>();
                }

                r.Features = map;
            }

            rules.Add(r);
        }

        return rules;
    }

    private static string? ReadString(System.Text.Json.Nodes.JsonNode? node)
        => node is System.Text.Json.Nodes.JsonValue v &&
           v.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? v.GetValue<string>()
            : null;

    /// <summary>旧字典形态的规则解析，仅为兼容保留。</summary>
    private static List<Rule>? _ParseRules(Dictionary<string, object?> dict)
    {
        if (!dict.TryGetValue("rules", out var raw) || raw is not List<object?> list) return null;
        var rules = new List<Rule>();
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> rule) continue;
            var r = new Rule { Action = rule.TryGetValue("action", out var a) && a is string s ? s : "allow" };
            if (rule.TryGetValue("os", out var osRaw) && osRaw is Dictionary<string, object?> os)
            {
                r.Os = new OsRule
                {
                    Name = os.TryGetValue("name", out var n) && n is string ns ? ns : null,
                    Version = os.TryGetValue("version", out var ver) && ver is string vs ? vs : null,
                    Arch = os.TryGetValue("arch", out var arc) && arc is string ac ? ac : null
                };
            }

            if (rule.TryGetValue("features", out var fRaw) && fRaw is Dictionary<string, object?> features)
            {
                r.Features = features.Where(kv => kv.Value is bool).ToDictionary(kv => kv.Key, kv => (bool)kv.Value!);
            }

            rules.Add(r);
        }

        return rules;
    }

    public static string Substitute(string input, IReadOnlyDictionary<string, string> values)
        => ParamRegex.Replace(input, m =>
        {
            var key = m.Groups[1].Value;
            return values.TryGetValue(key, out var value) ? value : m.Value;
        });
}
