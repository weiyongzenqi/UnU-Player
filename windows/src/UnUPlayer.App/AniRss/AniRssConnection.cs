using UnUPlayer.App.Services;

namespace UnUPlayer.App.AniRss;

/// <summary>Ani-RSS 本地连接设置：API Key 只保存 DPAPI unu-sec:v2: 密文，明文不进入设置 JSON。</summary>
public sealed class AniRssSettings
{
    public const string ApiKeyPurpose = "anirss:api-key";
    public const int MaxProtectedKeyChars = 8192;

    public string BaseUrl { get; set; } = string.Empty;
    public bool CleartextConfirmed { get; set; }
    public string ApiKeyProtected { get; set; } = string.Empty;

    public void Normalize()
    {
        var url = BaseUrl ?? string.Empty;
        if (url.Any(char.IsControl)) url = new string(url.Where(ch => !char.IsControl(ch)).ToArray());
        url = url.Trim();
        if (url.Length > AniRssPolicy.MaxBaseUrlChars) url = url[..AniRssPolicy.MaxBaseUrlChars];
        BaseUrl = url;
        var protectedKey = (ApiKeyProtected ?? string.Empty).Trim();
        if (protectedKey.Length > MaxProtectedKeyChars ||
            protectedKey.Any(char.IsControl) ||
            !SecretVault.IsProtected(protectedKey))
        {
            protectedKey = string.Empty;
        }
        ApiKeyProtected = protectedKey;
        if (BaseUrl.Length == 0 ||
            !BaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            CleartextConfirmed = false;
        }
    }
}

/// <summary>连接状态快照：供设置页显示，不包含明文密钥。</summary>
public sealed record AniRssConnectionInspection(
    AniRssConnectionState State,
    string? ErrorMessage);

/// <summary>请求上下文：仅由已确认的连接状态解析得到，不进入设置、日志或界面回显。</summary>
public sealed record AniRssRequestContext(string BaseUrl, string ApiKey);

/// <summary>
/// Ani-RSS 连接凭据管理：保存前先以目标地址与密钥调用 /api/config 验证版本与可用性，
/// 失败不改动现有配置；API Key 留空时保留已解密的旧密钥；清除只影响本机配置。
/// </summary>
public static class AniRssConnectionService
{
    private static readonly SemaphoreSlim ConnectionGate = new(1, 1);
    private static readonly object StateGate = new();
    private static readonly object InspectionCacheGate = new();
    private static (string BaseUrl, bool CleartextConfirmed, string ProtectedKey, AniRssConnectionInspection Result)? _inspectionCache;

    private static (string BaseUrl, bool CleartextConfirmed, string ProtectedKey) Snapshot(AniRssSettings settings)
    {
        lock (StateGate)
        {
            return (
                settings.BaseUrl ?? string.Empty,
                settings.CleartextConfirmed,
                settings.ApiKeyProtected ?? string.Empty);
        }
    }

    private static AniRssConnectionInspection InspectSnapshot(
        string baseUrl,
        bool cleartextConfirmed,
        string protectedKey)
    {
        var validation = AniRssPolicy.ValidateBaseUrl(baseUrl, cleartextConfirmed);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new AniRssConnectionInspection(
                new AniRssConnectionState(string.Empty, false, false),
                null);
        }
        if (!validation.IsValid)
        {
            return new AniRssConnectionInspection(
                new AniRssConnectionState(baseUrl, false, cleartextConfirmed),
                validation.ErrorMessage ?? "Ani-RSS 地址无效");
        }
        if (string.IsNullOrWhiteSpace(protectedKey) || !SecretVault.IsProtected(protectedKey))
        {
            return new AniRssConnectionInspection(
                new AniRssConnectionState(validation.NormalizedUrl!, false, validation.RequiresCleartextConfirmation),
                "API Key 尚未配置");
        }
        try
        {
            var key = SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, protectedKey).Trim();
            if (key.Length == 0)
            {
                return new AniRssConnectionInspection(
                    new AniRssConnectionState(validation.NormalizedUrl!, false, validation.RequiresCleartextConfirmation),
                    "API Key 尚未配置");
            }
        }
        catch (SecretProtectionException)
        {
            return new AniRssConnectionInspection(
                new AniRssConnectionState(validation.NormalizedUrl!, false, validation.RequiresCleartextConfirmation),
                "安全凭据无法解密，请重新输入 API Key");
        }
        return new AniRssConnectionInspection(
            new AniRssConnectionState(validation.NormalizedUrl!, true, validation.RequiresCleartextConfirmation),
            null);
    }

    public static AniRssConnectionInspection Inspect(AniRssSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = Snapshot(settings);
        lock (InspectionCacheGate)
        {
            if (_inspectionCache is { } cached &&
                string.Equals(cached.BaseUrl, snapshot.BaseUrl, StringComparison.Ordinal) &&
                cached.CleartextConfirmed == snapshot.CleartextConfirmed &&
                string.Equals(cached.ProtectedKey, snapshot.ProtectedKey, StringComparison.Ordinal))
            {
                return cached.Result;
            }
        }
        var result = InspectSnapshot(snapshot.BaseUrl, snapshot.CleartextConfirmed, snapshot.ProtectedKey);
        lock (InspectionCacheGate)
        {
            _inspectionCache = (snapshot.BaseUrl, snapshot.CleartextConfirmed, snapshot.ProtectedKey, result);
        }
        return result;
    }

    /// <summary>解析可用于后续请求的已确认连接；同一锁快照内取出一致的地址、明文确认与密钥。</summary>
    public static bool TryResolveRequestContext(
        AniRssSettings settings,
        out AniRssRequestContext? context,
        out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(settings);
        context = null;
        var snapshot = Snapshot(settings);
        if (string.IsNullOrWhiteSpace(snapshot.BaseUrl))
        {
            errorMessage = "Ani-RSS 尚未连接";
            return false;
        }
        var validation = AniRssPolicy.ValidateBaseUrl(snapshot.BaseUrl, snapshot.CleartextConfirmed);
        if (!validation.IsValid)
        {
            errorMessage = validation.ErrorMessage ?? "Ani-RSS 地址无效";
            return false;
        }
        if (string.IsNullOrWhiteSpace(snapshot.ProtectedKey) || !SecretVault.IsProtected(snapshot.ProtectedKey))
        {
            errorMessage = "API Key 尚未配置";
            return false;
        }
        try
        {
            var key = SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, snapshot.ProtectedKey).Trim();
            if (key.Length == 0)
            {
                errorMessage = "API Key 尚未配置";
                return false;
            }
            context = new AniRssRequestContext(validation.NormalizedUrl!, key);
            errorMessage = null;
            return true;
        }
        catch (SecretProtectionException)
        {
            errorMessage = "安全凭据无法解密，请重新输入 API Key";
            return false;
        }
    }

    /// <summary>
    /// 验证并保存连接：网络验证与 DPAPI 加密全部成功后才写回设置；持久化回调抛错时回滚。
    /// 调用方负责在 settings 变化后触发 SettingsStore.RequestSave。
    /// </summary>
    public static async Task<AniRssServerProfile> SaveAsync(
        AniRssSettings settings,
        string? baseUrl,
        string? apiKey,
        bool cleartextConfirmed,
        AniRssClient client,
        Action? persist = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(client);
        await ConnectionGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            var validation = AniRssPolicy.ValidateBaseUrl(baseUrl, cleartextConfirmed);
            if (!validation.IsValid)
            {
                throw new AniRssException(validation.ErrorMessage ?? "Ani-RSS 地址无效");
            }
            var normalizedBase = validation.NormalizedUrl!;
            var suppliedKey = (apiKey ?? string.Empty).Trim();
            string? newProtectedKey = null;
            string plainKey;
            string previousKeyProtected;
            lock (StateGate)
            {
                previousKeyProtected = settings.ApiKeyProtected ?? string.Empty;
            }
            if (suppliedKey.Length > 0)
            {
                plainKey = AniRssPolicy.NormalizeApiKey(suppliedKey);
                newProtectedKey = await Task.Run(
                    () => SecretVault.Protect(AniRssSettings.ApiKeyPurpose, plainKey),
                    ct).ConfigureAwait(true);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(previousKeyProtected) ||
                    !SecretVault.IsProtected(previousKeyProtected))
                {
                    throw new AniRssException("API Key 不能为空");
                }
                plainKey = SecretVault.Unprotect(AniRssSettings.ApiKeyPurpose, previousKeyProtected).Trim();
                if (plainKey.Length == 0) throw new AniRssException("API Key 不能为空");
            }
            ct.ThrowIfCancellationRequested();
            var profile = await client.GetProfileAsync(normalizedBase, plainKey, ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            var finalProtectedKey = newProtectedKey ?? previousKeyProtected;
            string previousBaseUrl;
            bool previousCleartext;
            lock (StateGate)
            {
                previousBaseUrl = settings.BaseUrl ?? string.Empty;
                previousCleartext = settings.CleartextConfirmed;
                settings.BaseUrl = normalizedBase;
                settings.CleartextConfirmed = validation.RequiresCleartextConfirmation;
                settings.ApiKeyProtected = finalProtectedKey;
            }
            try
            {
                persist?.Invoke();
            }
            catch (Exception ex)
            {
                lock (StateGate)
                {
                    settings.BaseUrl = previousBaseUrl;
                    settings.CleartextConfirmed = previousCleartext;
                    settings.ApiKeyProtected = previousKeyProtected;
                }
                throw new AniRssException("Ani-RSS 设置保存失败", ex);
            }
            return profile;
        }
        finally
        {
            ConnectionGate.Release();
        }
    }

    /// <summary>清除本机保存的服务地址与 API Key；不修改 Ani-RSS 服务端订阅。</summary>
    public static async Task ClearAsync(
        AniRssSettings settings,
        Action? persist = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await ConnectionGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            ct.ThrowIfCancellationRequested();
            string previousBaseUrl;
            bool previousCleartext;
            string previousKeyProtected;
            lock (StateGate)
            {
                previousBaseUrl = settings.BaseUrl ?? string.Empty;
                previousCleartext = settings.CleartextConfirmed;
                previousKeyProtected = settings.ApiKeyProtected ?? string.Empty;
            }
            ct.ThrowIfCancellationRequested();
            lock (StateGate)
            {
                settings.BaseUrl = string.Empty;
                settings.CleartextConfirmed = false;
                settings.ApiKeyProtected = string.Empty;
            }
            try
            {
                persist?.Invoke();
            }
            catch (Exception ex)
            {
                lock (StateGate)
                {
                    settings.BaseUrl = previousBaseUrl;
                    settings.CleartextConfirmed = previousCleartext;
                    settings.ApiKeyProtected = previousKeyProtected;
                }
                throw new AniRssException("Ani-RSS 断开连接失败", ex);
            }
        }
        finally
        {
            ConnectionGate.Release();
        }
    }
}
