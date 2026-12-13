using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LocalMediaManager.Bridge;

public sealed record JavinizerProxySyncResult(
    bool Attempted,
    bool Succeeded,
    bool Changed,
    string? Message);

/// <summary>
/// Synchronizes LMM's effective outbound proxy configuration into a running
/// self-hosted javinizer-go instance via GET /api/v1/config,
/// POST /api/v1/proxy/test (to obtain verification_token), and PUT /api/v1/config.
/// </summary>
public sealed class JavinizerConfigSyncService(
    Func<int, ProviderNetworkSettingsDto?, HttpClient>? clientFactory = null,
    string? relayUrl = null)
{
    private readonly Func<int, ProviderNetworkSettingsDto?, HttpClient> createClient =
        clientFactory ?? ((timeoutSeconds, network) => ProviderHttpClients.Create(timeoutSeconds, network));
    private readonly string? containerRelayUrl = string.IsNullOrWhiteSpace(relayUrl) ? null : relayUrl.Trim();

    public async Task<JavinizerProxySyncResult> SyncProxyAsync(
        JavinizerSettingsDto javinizer,
        ProviderNetworkSettingsDto network,
        CancellationToken token = default)
    {
        JavinizerSettingsDto cleanJavinizer = MetadataProviderSettingsService.NormalizeJavinizer(javinizer);
        ProviderNetworkSettingsDto cleanNetwork = MetadataProviderSettingsService.NormalizeNetwork(network);
        if (!cleanJavinizer.Enabled
            || !Uri.TryCreate(cleanJavinizer.BaseUrl, UriKind.Absolute, out Uri? baseUri)
            || baseUri.Scheme is not ("http" or "https")) {
            return new(false, false, false, null);
        }

        ProxySyncTarget? target = ResolveTargetProxy(cleanNetwork, baseUri, containerRelayUrl);
        if (target is null)
            return new(false, true, false, null);

        try {
            using HttpClient client = CreateConfiguredClient(20, baseUri, cleanJavinizer.ApiToken, cleanNetwork);
            using HttpResponseMessage getResp = await client.GetAsync("api/v1/config", token).ConfigureAwait(false);
            if (!getResp.IsSuccessStatusCode) {
                string msg = $"Javinizer 代理自动同步跳过：读取配置失败（HTTP {(int)getResp.StatusCode}）。";
                RuntimeLogHub.WriteApp("WARN", "javinizer.proxy_sync", msg);
                return new(true, false, false, msg);
            }

            string rawConfig = await getResp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (JsonNode.Parse(rawConfig) is not JsonObject configObj) {
                const string msg = "Javinizer 代理自动同步跳过：配置格式无效。";
                RuntimeLogHub.WriteApp("WARN", "javinizer.proxy_sync", msg);
                return new(true, false, false, msg);
            }

            JsonObject scrapers = EnsureObject(configObj, "scrapers");
            JsonObject proxy = EnsureObject(scrapers, "proxy");
            JsonObject profiles = EnsureObject(proxy, "profiles");

            bool currentEnabled = proxy["enabled"]?.GetValueKind() == JsonValueKind.True;
            string currentDefault = proxy["default_profile"]?.GetValueKind() == JsonValueKind.String
                ? (proxy["default_profile"]!.GetValue<string>() ?? "").Trim()
                : "";
            JsonObject? activeProfile = !string.IsNullOrWhiteSpace(currentDefault) && profiles[currentDefault] is JsonObject ap
                ? ap
                : profiles["main"] as JsonObject;
            string currentUrl = ReadString(activeProfile, "url");
            string currentUser = ReadString(activeProfile, "username");
            string currentPass = ReadString(activeProfile, "password");

            if (!target.Enabled) {
                if (!currentEnabled)
                    return new(true, true, false, null);

                proxy["enabled"] = false;
                configObj["proxy_verification_tokens"] = new JsonObject();
                return await PutConfigAsync(client, configObj, "已同步关闭 Javinizer 内部代理。", token).ConfigureAwait(false);
            }

            bool alreadyMatches = currentEnabled
                && string.Equals(currentUrl.TrimEnd('/'), target.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                && string.Equals(currentUser, target.Username, StringComparison.Ordinal)
                && string.Equals(currentPass, target.Password, StringComparison.Ordinal);
            if (alreadyMatches)
                return new(true, true, false, null);

            string profileName = string.IsNullOrWhiteSpace(currentDefault) ? "main" : currentDefault;
            profiles[profileName] = new JsonObject {
                ["url"] = target.Url,
                ["username"] = target.Username,
                ["password"] = target.Password,
            };
            proxy["enabled"] = true;
            proxy["default_profile"] = profileName;

            var testPayload = new JsonObject {
                ["mode"] = "direct",
                ["proxy"] = new JsonObject {
                    ["enabled"] = true,
                    ["default_profile"] = profileName,
                    ["profile"] = profileName,
                    ["profiles"] = JsonNode.Parse(profiles.ToJsonString()),
                },
            };

            using var testContent = new StringContent(testPayload.ToJsonString(), Encoding.UTF8, "application/json");
            using HttpResponseMessage testResp = await client.PostAsync("api/v1/proxy/test", testContent, token).ConfigureAwait(false);
            string testBody = await testResp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (!testResp.IsSuccessStatusCode) {
                string detail = JavinizerProvider.FormatScrapeFailureMessage((int)testResp.StatusCode, testBody);
                string msg = $"Javinizer 代理连通性验证未通过，未自动写入代理配置（{detail}）。";
                RuntimeLogHub.WriteApp("WARN", "javinizer.proxy_sync", msg);
                return new(true, false, false, msg);
            }

            (bool testSuccess, string? verificationToken, string? testMessage) = ParseProxyTestResponse(testBody);
            if (!testSuccess || string.IsNullOrWhiteSpace(verificationToken)) {
                string reason = string.IsNullOrWhiteSpace(testMessage) ? "未返回有效验证令牌" : testMessage;
                string msg = $"Javinizer 代理连通性验证未通过，未自动写入代理配置（{reason}）。";
                RuntimeLogHub.WriteApp("WARN", "javinizer.proxy_sync", msg);
                return new(true, false, false, msg);
            }

            configObj["proxy_verification_tokens"] = new JsonObject {
                ["global"] = verificationToken,
            };

            return await PutConfigAsync(client, configObj, "已自动同步代理配置到 Javinizer。", token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
            throw;
        } catch (Exception err) {
            string safeErr = RuntimeLogService.RedactText(err.Message, hideMediaFileNames: false);
            string msg = $"Javinizer 代理自动同步未完成：{safeErr}";
            RuntimeLogHub.WriteApp("WARN", "javinizer.proxy_sync", msg);
            return new(true, false, false, msg);
        }
    }

    internal static ProxySyncTarget? ResolveTargetProxy(ProviderNetworkSettingsDto cleanNetwork, Uri javinizerBaseUri, string? relayUrl = null)
    {
        if (cleanNetwork.ProxyMode.Equals("Direct", StringComparison.OrdinalIgnoreCase))
            return new(false, "", "", "");

        bool useRelayForLocalContainer = !string.IsNullOrWhiteSpace(relayUrl)
            && ProviderHttpClients.IsInternalHost(javinizerBaseUri.Host);

        if (cleanNetwork.ProxyMode.Equals("Manual", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(cleanNetwork.ProxyUrl, UriKind.Absolute, out Uri? manualUri)
            && manualUri.Scheme is "http" or "https") {
            if (useRelayForLocalContainer && IsLoopbackHost(manualUri.Host))
                return new(true, relayUrl!, "", "");
            return new(
                true,
                NormalizeProxyUrlForJavinizer(manualUri, javinizerBaseUri),
                cleanNetwork.Username ?? "",
                cleanNetwork.Password ?? "");
        }

        if (cleanNetwork.ProxyMode.Equals("System", StringComparison.OrdinalIgnoreCase)) {
            if (useRelayForLocalContainer)
                return new(true, relayUrl!, "", "");
            if (ProviderHttpClients.ResolveProxyUri(includeImageEnvFallbacks: false) is { } envUri) {
                (string user, string pass) = ExtractUserInfo(envUri);
                return new(
                    true,
                    NormalizeProxyUrlForJavinizer(envUri, javinizerBaseUri),
                    user,
                    pass);
            }
        }

        return null;
    }

    internal static string NormalizeProxyUrlForJavinizer(Uri proxyUri, Uri javinizerBaseUri)
    {
        var builder = new UriBuilder(proxyUri) {
            UserName = "",
            Password = "",
        };
        if (javinizerBaseUri.IsLoopback && IsLoopbackHost(builder.Host))
            builder.Host = "host.docker.internal";
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }

    private static bool IsLoopbackHost(string host)
    {
        string trimmed = (host ?? "").Trim().Trim('[', ']');
        if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(trimmed, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    private static (string User, string Pass) ExtractUserInfo(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.UserInfo))
            return ("", "");
        int sep = uri.UserInfo.IndexOf(':');
        if (sep < 0)
            return (Uri.UnescapeDataString(uri.UserInfo), "");
        return (
            Uri.UnescapeDataString(uri.UserInfo[..sep]),
            Uri.UnescapeDataString(uri.UserInfo[(sep + 1)..]));
    }

    private static async Task<JavinizerProxySyncResult> PutConfigAsync(
        HttpClient client, JsonObject configObj, string successMessage, CancellationToken token)
    {
        using var content = new StringContent(configObj.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage putResp = await client.PutAsync("api/v1/config", content, token).ConfigureAwait(false);
        if (!putResp.IsSuccessStatusCode) {
            string body = await putResp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            string detail = JavinizerProvider.FormatScrapeFailureMessage((int)putResp.StatusCode, body);
            string msg = $"Javinizer 代理配置写入失败（{detail}）。";
            RuntimeLogHub.WriteApp("WARN", "javinizer.proxy_sync", msg);
            return new(true, false, false, msg);
        }

        RuntimeLogHub.WriteApp("INFO", "javinizer.proxy_sync", successMessage);
        return new(true, true, true, successMessage);
    }

    private HttpClient CreateConfiguredClient(int timeoutSeconds, Uri baseUri, string apiToken, ProviderNetworkSettingsDto network)
    {
        HttpClient client = createClient(timeoutSeconds, ProviderHttpClients.ForEndpoint(baseUri.ToString(), network));
        if (client.BaseAddress is null)
            client.BaseAddress = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/");
        if (!string.IsNullOrWhiteSpace(apiToken))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiToken.Trim());
        return client;
    }

    private static JsonObject EnsureObject(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject existing)
            return existing;
        var created = new JsonObject();
        parent[key] = created;
        return created;
    }

    private static string ReadString(JsonObject? obj, string key)
    {
        if (obj is null || obj[key]?.GetValueKind() != JsonValueKind.String)
            return "";
        return (obj[key]!.GetValue<string>() ?? "").Trim();
    }

    private static (bool Success, string? Token, string? Message) ParseProxyTestResponse(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return (false, null, "空响应");
        try {
            using JsonDocument doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return (false, null, "非 JSON 对象响应");
            bool success = doc.RootElement.TryGetProperty("success", out JsonElement okEl)
                && okEl.ValueKind == JsonValueKind.True;
            string? token = doc.RootElement.TryGetProperty("verification_token", out JsonElement tokEl)
                && tokEl.ValueKind == JsonValueKind.String
                ? tokEl.GetString()?.Trim()
                : null;
            string? message = doc.RootElement.TryGetProperty("message", out JsonElement msgEl)
                && msgEl.ValueKind == JsonValueKind.String
                ? msgEl.GetString()?.Trim()
                : null;
            return (success, token, message);
        } catch (JsonException) {
            return (false, null, "响应 JSON 解析失败");
        }
    }

    internal sealed record ProxySyncTarget(bool Enabled, string Url, string Username, string Password);
}
