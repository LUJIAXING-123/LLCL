using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LLCL.Core.Account;

/// <summary>
/// 微软账号登录：OAuth 2.0 设备码流程。
/// <para>
/// 相比授权码流程，设备码不需要在本地起回调端口，也不需要内嵌浏览器，
/// 用户只需在任意设备上打开链接输入验证码即可，兼容性最好。
/// </para>
/// <para>
/// 流程：设备码 → 轮询拿 Microsoft 令牌 → Xbox Live → XSTS → Minecraft 令牌 → 档案。
/// </para>
/// </summary>
public static class MicrosoftAuth
{
    /// <summary>
    /// 微软账号登录客户端 ID。
    /// <para>
    /// 取自 PrismLauncher 的公开配置（CMakeLists.txt 中的 Launcher_MSA_CLIENT_ID），
    /// 是开源启动器注册的 Azure 应用，权限范围包含 Xbox 与 Minecraft 服务。
    /// 此前使用的 0000000040xxxxxx / 0000000044xxxxxx 均为微软自家应用的 ID，
    /// 第三方拿不到 Minecraft 服务权限，login_with_xbox 一律返回 403。
    /// </para>
    /// </summary>
    private const string ClientId = "c36a9fb6-4f2a-41ff-90bd-ae7cc92031eb";

    /// <summary>
    /// 设备码与令牌端点：必须走 Entra ID 的 consumers 租户。
    /// 自注册的 GUID 应用在 login.live.com 上会被拒绝（invalid_client）。
    /// </summary>
    private const string DeviceCodeUrl =
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";

    private const string TokenUrl =
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";

    /// <summary>
    /// 授权范围。
    /// <para>
    /// 必须与 PrismLauncher 完全一致：XboxLive.SignIn XboxLive.offline_access。
    /// 注意大小写与 XboxLive. 前缀——写成 XboxLive.signin offline_access
    /// 时虽然也能拿到令牌，但缺少 Minecraft 服务所需的声明，
    /// XSTS 之后的 launcher/login 会一律返回 403。
    /// </para>
    /// </summary>
    private const string Scope = "XboxLive.SignIn XboxLive.offline_access";

    private const string XblUrl = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsUrl = "https://xsts.auth.xboxlive.com/xsts/authorize";

    /// <summary>
    /// Minecraft 访问令牌端点。
    /// 使用 launcher/login 而非已废弃的 authentication/login_with_xbox，
    /// 后者对合法账号也会返回 403。
    /// </summary>
    private const string McLoginUrl = "https://api.minecraftservices.com/launcher/login";

    private const string McProfileUrl = "https://api.minecraftservices.com/minecraft/profile";

    /// <summary>设备码授权会话。</summary>
    public sealed record DeviceCodeSession(
        string DeviceCode,
        string UserCode,
        string VerificationUri,
        string VerificationUriComplete,
        int IntervalSeconds,
        DateTime ExpiresAt);

    /// <summary>
    /// 第一步：请求设备码，返回给用户看的验证链接与代码。
    /// </summary>
    public static async Task<DeviceCodeSession> RequestDeviceCodeAsync(CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scope,
            ["response_type"] = "device_code"
        };

        using var resp = await Net.Http.Client.PostAsync(DeviceCodeUrl,
            new FormUrlEncodedContent(form), ct).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
            throw new AuthException($"请求登录验证码失败（HTTP {(int)resp.StatusCode}）");

        var node = JsonNode.Parse(body)
            ?? throw new AuthException("登录服务返回了无法解析的数据");

        var deviceCode = node["device_code"]?.GetValue<string>();
        var userCode = node["user_code"]?.GetValue<string>();
        var verifyUri = node["verification_uri"]?.GetValue<string>();
        var expireIn = node["expires_in"]?.GetValue<int>() ?? 900;
        var interval = node["interval"]?.GetValue<int>() ?? 5;

        if (deviceCode is null || userCode is null || verifyUri is null)
            throw new AuthException("登录服务返回的数据不完整");

        return new DeviceCodeSession(
            deviceCode,
            userCode,
            verifyUri,
            $"{verifyUri}?otc={userCode}",
            Math.Max(2, interval),
            DateTime.Now.AddSeconds(expireIn));
    }

    /// <summary>
    /// 第二步：轮询直到用户在浏览器完成授权。
    /// 用户取消时抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static async Task<AccountEntry> WaitForAuthorizationAsync(
        DeviceCodeSession session, AuthProgress? progress = null, CancellationToken ct = default)
    {
        while (DateTime.Now < session.ExpiresAt)
        {
            ct.ThrowIfCancellationRequested();

            var token = await _PollTokenAsync(session.DeviceCode, ct).ConfigureAwait(false);

            if (token is not null)
            {
                progress?.Invoke("已获取微软授权，正在验证 Xbox 账号…");
                return await _CompleteLoginAsync(token.AccessToken, token.RefreshToken, progress, ct)
                    .ConfigureAwait(false);
            }

            await Task.Delay(TimeSpan.FromSeconds(session.IntervalSeconds), ct).ConfigureAwait(false);
        }

        throw new AuthException("验证码已过期，请重新开始登录");
    }

    /// <summary>
    /// 用刷新令牌免登录获取账号（启动时自动续期）。
    /// 失败返回 null，调用方应引导用户重新登录。
    /// </summary>
    public static async Task<AccountEntry?> RefreshAsync(AccountEntry account, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(account.RefreshToken))
        {
            Logger.Warn($"账号 {account.Name} 缺少刷新令牌，无法续期");
            return null;
        }

        try
        {
            var token = await _RefreshTokenAsync(account.RefreshToken, ct).ConfigureAwait(false);
            if (token is null) return null;

            var updated = await _CompleteLoginAsync(token.AccessToken, token.RefreshToken,
                null, ct).ConfigureAwait(false);

            updated.Id = account.Id;
            return updated;
        }
        catch (Exception ex)
        {
            Logger.Warn($"微软账号续期失败: {ex.Message}");
            return null;
        }
    }

    // ---------------- 内部步骤 ----------------

    private sealed record TokenPair(string AccessToken, string? RefreshToken);

    /// <summary>轮询令牌端点。授权未完成返回 null，出错抛出异常。</summary>
    private static async Task<TokenPair?> _PollTokenAsync(string deviceCode, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scope,
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            ["device_code"] = deviceCode
        };

        using var resp = await Net.Http.Client.PostAsync(TokenUrl,
            new FormUrlEncodedContent(form), ct).ConfigureAwait(false);

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (resp.IsSuccessStatusCode)
        {
            var node = JsonNode.Parse(body);
            var access = node?["access_token"]?.GetValue<string>();
            var refresh = node?["refresh_token"]?.GetValue<string>();
            if (access is null) return null;
            return new TokenPair(access, refresh);
        }

        // 常见的错误：authorization_pending（还在等用户操作）、
        // authorization_declined（用户拒绝）、expired_token（过期）
        var error = _ReadError(body);

        if (error == "authorization_pending") return null;
        if (error == "slow_down")
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            return null;
        }

        throw new AuthException(error switch
        {
            "authorization_declined" => "已在浏览器中拒绝授权",
            "expired_token" => "验证码已过期，请重新开始登录",
            "bad_verification_code" => "验证码无效，请重新开始登录",
            _ => $"微软登录失败：{error ?? "未知错误"}"
        });
    }

    private static async Task<TokenPair?> _RefreshTokenAsync(string refreshToken, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scope"] = Scope,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken
        };

        using var resp = await Net.Http.Client.PostAsync(TokenUrl,
            new FormUrlEncodedContent(form), ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var node = JsonNode.Parse(body);
        var access = node?["access_token"]?.GetValue<string>();
        var refresh = node?["refresh_token"]?.GetValue<string>() ?? refreshToken;
        if (access is null) return null;
        return new TokenPair(access, refresh);
    }

    private static string? _ReadError(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            return node?["error"]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>微软令牌 → XBL → XSTS → Minecraft 令牌 → 档案。</summary>
    private static async Task<AccountEntry> _CompleteLoginAsync(string microsoftToken,
        string? refreshToken, AuthProgress? progress, CancellationToken ct)
    {
        progress?.Invoke("正在登录 Xbox Live…");

        // 1. Xbox Live 用户令牌
        // 注意：RpsTicket 必须是 "d=<令牌>" 形式，直接传裸令牌会被拒绝
        var xblPayload = new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["AuthMethod"] = "RPS",
                ["SiteName"] = "user.auth.xboxlive.com",
                ["RpsTicket"] = "d=" + microsoftToken
            },
            ["RelyingParty"] = "http://auth.xboxlive.com",
            ["TokenType"] = "JWT"
        };

        var xbl = await _PostJsonAsync(XblUrl, xblPayload, ct, xboxContract: true).ConfigureAwait(false);
        var xblToken = xbl?["Token"]?.GetValue<string>()
                       ?? throw new AuthException("Xbox Live 验证失败（可能账号未开通 Xbox 服务）");

        progress?.Invoke("正在验证 Xbox 安全令牌…");

        // 2. XSTS 令牌
        // 关键：Properties 中必须同时包含 SandboxId 与 UserTokens，
        // 顶层使用 RelyingParty 指向 Minecraft 服务。
        // 缺少 SandboxId 时 XSTS 仍会返回令牌，但该令牌不被 Minecraft 服务认可，
        // launcher/login 会一直返回 403。
        var xstsPayload = new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["SandboxId"] = "RETAIL",
                ["UserTokens"] = new JsonArray(xblToken)
            },
            ["RelyingParty"] = "rp://api.minecraftservices.com/",
            ["TokenType"] = "JWT"
        };

        var xsts = await _PostJsonAsync(XstsUrl, xstsPayload, ct, xboxContract: true).ConfigureAwait(false);
        var xstsToken = xsts?["Token"]?.GetValue<string>();

        if (xstsToken is null)
        {
            var xerr = xsts?["XErr"]?.GetValue<long>();
            throw new AuthException(xerr switch
            {
                2148916233L => "该微软账号没有 Xbox 档案，请先在 Xbox 官网创建档案",
                2148916235L => "该账号所在地区不支持 Xbox Live",
                2148916236L or 2148916237L => "该账号需要先完成成人验证",
                2148916238L => "该账号是未成年账号，需要家长同意后才能使用",
                _ => "Xbox 安全令牌验证失败"
            });
        }

        // userHash 必须从 XSTS 响应里取，XBL 响应里的 uhs 不能直接用于 Minecraft 登录
        // 显式判空：xui 数组、首个元素或 uhs 字段任一缺失都要给出明确错误，
        // 而不是让后面的字符串处理抛空引用。
        var xui = xsts?["DisplayClaims"]?["xui"] as JsonArray;
        var firstXui = xui is { Count: > 0 } ? xui[0] as JsonObject : null;
        var uhs = firstXui?["uhs"]?.GetValue<string>()
                    ?? throw new AuthException("XSTS 返回数据缺少用户哈希");

        // 诊断信息只记录账号身份，<b>绝不能记录完整响应</b>。
        // XSTS 响应里含有有效的 Token 字段，写进日志等于把令牌明文留在磁盘上，
        // 用户导出诊断包时就会一起带出去。
        try
        {
            var diagXuid = xui is { Count: > 0 } ? xui[0]?["xid"]?.GetValue<string>() : null;
            Logger.Info($"[认证] XSTS 通过，XUID={diagXuid ?? "(未知)"}");
        }
        catch { }

        progress?.Invoke("正在获取 Minecraft 令牌…");

        // 3. Minecraft 访问令牌
        // 注意：必须使用 launcher/login 端点，字段名为 xtoken，
        // 且带上 platform=PC_LAUNCHER。旧的 login_with_xbox 端点
        // 已不接受这种请求，会一律返回 403 FORBIDDEN。
        var mcPayload = new JsonObject
        {
            ["xtoken"] = $"XBL3.0 x={uhs};{xstsToken}",
            ["platform"] = "PC_LAUNCHER"
        };

        var (mc, mcStatus) = await _PostJsonWithStatusAsync(McLoginUrl, mcPayload, ct)
            .ConfigureAwait(false);

        var mcToken = mc?["access_token"]?.GetValue<string>();

        if (mcToken is null)
        {            Logger.Warn($"Minecraft 登录失败 HTTP {mcStatus}: {mc?.ToJsonString() ?? "空响应"}");

            if (mcStatus is 401 or 403)
            {
                throw new AuthException(
                    "微软拒绝签发 Minecraft 令牌。\n" +
                    "常见原因：\n" +
                    "1. 该账号未购买 Minecraft（或已迁移到其他微软账号）\n" +
                    "2. 该账号没有创建 Xbox 档案\n" +
                    "3. 登录时浏览器自动带入了错误的微软账号\n" +
                    "请用无痕窗口重新登录，并确认使用的是已购买游戏的账号。");
            }

            throw new AuthException(
                $"获取 Minecraft 令牌失败（HTTP {mcStatus}），请检查网络后重试");
        }

        // 令牌签发成功说明 XSTS 链路无误，问题只可能出在账号权限上，
        // 记下来便于区分「权限不足」与「网络/参数错误」。
        Logger.Info($"[认证诊断] Minecraft 令牌已签发，uhs={uhs}");

        progress?.Invoke("正在确认游戏所有权…");

        // 4. 档案（确认是否拥有游戏）
        var profileResult = await _GetJsonWithStatusAsync(McProfileUrl, mcToken, ct)
            .ConfigureAwait(false);

        if (profileResult.Node is null)
        {
            // 404 表示该账号没有 Minecraft 档案，即未购买
            if (profileResult.Status == 404)
            {
                // 把当前登录的 Xbox 用户哈希记进日志：
                // 若两次登录的 uhs 不同，说明浏览器自动登入了另一个账号。
                Logger.Warn($"[认证诊断] profile 404，当前 Xbox 用户哈希 uhs={uhs}");

                throw new AuthException(
                    "该微软账号没有 Java 版 Minecraft 档案。\n\n" +
                    "认证过程本身是成功的（Xbox 登录正常、令牌已签发），" +
                    "只是这个账号名下查不到游戏。常见原因：\n" +
                    "1. 浏览器自动登录了另一个微软账号 —— 请用无痕窗口重新登录，\n" +
                    "   并确认页面上显示的邮箱是正确的购买账号；\n" +
                    "2. 刚购买、Mojang 侧尚未同步，可等几分钟到几小时后重试；\n" +
                    "3. 购买的是基岩版而非 Java 版。\n\n" +
                    $"当前登录的 Xbox 用户哈希：{uhs}");
            }

            if (profileResult.Status == 401)
                throw new AuthException("Minecraft 令牌验证失败，请重新登录");

            throw new AuthException(
                $"读取游戏档案失败（HTTP {profileResult.Status}），请检查网络后重试");
        }

        var profile = profileResult.Node;

        var name = profile["name"]?.GetValue<string>()
                   ?? throw new AuthException("无法读取游戏档案");
        var uuid = profile["id"]?.GetValue<string>()
                   ?? throw new AuthException("无法读取游戏档案");

        // XUID 只存在于访问令牌的载荷里，接口不会单独返回。
        // 缺少它游戏无法识别正版身份，Realms 与部分正版服务器会拒绝。
        var xuid = TryReadXuid(mcToken);
        if (xuid is null)
            Logger.Warn("[认证] 未能从访问令牌解析出 XUID，Realms 可能不可用");

        return new AccountEntry
        {
            Kind = AccountKind.Microsoft,
            Name = name,
            Uuid = uuid,
            AccessToken = mcToken,
            RefreshToken = refreshToken,
            Xuid = xuid,
            ExpiresAt = DateTime.Now.AddHours(24)
        };
    }

    /// <summary>
    /// 解析访问令牌（JWT）的载荷。失败返回 null，不抛异常。
    /// </summary>
    public static JsonObject? ReadClaims(string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) return null;

        try
        {
            var parts = accessToken.Split('.');
            if (parts.Length < 2) return null;

            // JWT 用 Base64Url，需要补齐填充字符
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = (payload.Length % 4) switch
            {
                2 => payload + "==",
                3 => payload + "=",
                0 => payload,
                _ => string.Empty
            };

            if (payload.Length == 0) return null;

            return JsonNode.Parse(System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(payload))) as JsonObject;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[认证] 解析访问令牌失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 从 Minecraft 访问令牌里取出 XUID。
    /// 解析失败返回 null，不抛异常——缺 XUID 只影响 Realms，不该阻断登录。
    /// </summary>
    public static string? TryReadXuid(string? accessToken)
    {
        var json = ReadClaims(accessToken);
        var xuid = json?["xuid"]?.GetValue<string>();

        return string.IsNullOrWhiteSpace(xuid) ? null : xuid;
    }

    /// <summary>
    /// 判断令牌是否真的绑定了指定档案。
    /// <para>
    /// 有些令牌虽然能通过 profile 接口，但载荷里缺少 <c>profiles.mc</c> 绑定，
    /// 拿去调 sessionserver 的 join 会直接返回
    /// 403 ForbiddenOperationException: Profile not found，
    /// 表现就是连不上任何正版服务器。
    /// 这种令牌必须重新签发，不能因为没过期就继续复用。
    /// </para>
    /// </summary>
    public static bool HasProfileBinding(string? accessToken, string? uuid)
    {
        var json = ReadClaims(accessToken);
        if (json is null) return false;

        var normalized = (uuid ?? string.Empty).Replace("-", string.Empty).ToLowerInvariant();
        if (normalized.Length == 0) return false;

        // 新式令牌带 profiles.mc
        var bound = json["profiles"]?["mc"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(bound))
            return string.Equals(bound.Replace("-", string.Empty), normalized,
                StringComparison.OrdinalIgnoreCase);

        // 有些令牌把档案放在 pfd 数组里
        if (json["pfd"] is JsonArray pfd)
        {
            foreach (var item in pfd)
            {
                var id = item?["id"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(id) &&
                    string.Equals(id.Replace("-", string.Empty), normalized,
                        StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }

    /// <summary>带状态码的 POST，便于区分认证失败与网络故障。</summary>
    private static async Task<(JsonNode? Node, int Status)> _PostJsonWithStatusAsync(string url,
        JsonObject payload, CancellationToken ct)
    {
        try
        {
            using var resp = await Net.Http.Client.PostAsync(url,
                new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
                ct).ConfigureAwait(false);

            var status = (int)resp.StatusCode;
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (body.Length == 0)
            {
                Logger.Warn($"{url} 返回空响应（HTTP {status}）");
                return (null, status);
            }

            var node = JsonNode.Parse(body);

            if (!resp.IsSuccessStatusCode)
                Logger.Warn($"{url} 返回 HTTP {status}：{body[..Math.Min(250, body.Length)]}");

            return (node, status);
        }
        catch (Exception ex)
        {
            Logger.Warn($"请求 {url} 失败: {ex.Message}");
            return (null, 0);
        }
    }
    /// <summary>
    /// Xbox Live 系列接口要求携带 x-xbl-contract-version 请求头。
    /// 缺少它时 XBL/XSTS 仍会返回令牌，但令牌权限不完整，
    /// Minecraft 服务会以 403 拒绝，这是此前一直失败的关键原因。
    /// </summary>
    private static async Task<JsonNode?> _PostJsonAsync(string url, JsonObject payload,
        CancellationToken ct, bool xboxContract = false)
    {
        // Xbox 认证域名在部分网络下首连很慢，HttpClient 的连接超时是 8 秒，
        // 偶发会以「The operation was canceled」直接失败。
        // 认证链路一旦中断就只能让用户重新登录，代价太高，因此这里重试。
        const int attempts = 3;

        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload.ToJsonString(),
                        System.Text.Encoding.UTF8, "application/json")
                };

                if (xboxContract)
                {
                    req.Headers.Add("x-xbl-contract-version", "1");
                    req.Headers.Accept.ParseAdd("application/json");
                }

                using var resp = await Net.Http.Client.SendAsync(req, ct).ConfigureAwait(false);

                var status = (int)resp.StatusCode;
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                if (body.Length == 0)
                {
                    Logger.Warn($"{url} 返回空响应（HTTP {status}）");
                    return null;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    Logger.Warn($"{url} 返回 HTTP {status}：{body[..Math.Min(250, body.Length)]}");

                    // 4xx 是请求本身的问题，重试没有意义
                    if (status is >= 400 and < 500) return null;

                    continue;
                }

                return JsonNode.Parse(body);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warn($"请求 {url} 失败（第 {attempt}/{attempts} 次）: {ex.Message}");

                if (attempt == attempts) return null;

                // 退避一下再试，避开瞬时拥塞
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
            }
        }

        return null;
    }

    /// <summary>带状态码的 GET 请求，用于区分「未购买」和「网络故障」。</summary>
    private static async Task<(JsonNode? Node, int Status)> _GetJsonWithStatusAsync(string url,
        string token, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            using var resp = await Net.Http.Client.SendAsync(req, ct).ConfigureAwait(false);
            var status = (int)resp.StatusCode;

            if (!resp.IsSuccessStatusCode)
            {
                Logger.Warn($"{url} 返回 HTTP {status}");
                return (null, status);
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (JsonNode.Parse(body), status);
        }
        catch (Exception ex)
        {
            Logger.Warn($"请求 {url} 失败: {ex.Message}");
            return (null, 0);
        }
    }
    private static async Task<JsonNode?> _GetJsonAsync(string url, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        using var resp = await Net.Http.Client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try { return JsonNode.Parse(body); } catch { return null; }
    }
}







