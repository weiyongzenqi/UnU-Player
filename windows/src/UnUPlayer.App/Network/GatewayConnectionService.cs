using UnUPlayer.App.Services;

namespace UnUPlayer.App.Network;

/// <summary>网关运行期状态快照：供设置页显示，不包含明文密钥。</summary>
public sealed record GatewayRuntimeState(
    bool UsesCustomBaseUrl,
    bool HasIndependentApiKey,
    string? ErrorMessage,
    string? ApiKeyErrorMessage = null);

/// <summary>
/// 网关连接设置的保存、校验与运行期应用：DPAPI 加密、保存事务与运行期快照更新串行化；
/// 失败时回滚设置字段并保留可读错误，不记录明文密钥。
/// </summary>
public static class GatewayConnectionService
{
    private static readonly object StateGate = GatewaySettings.SyncRoot;
    private static readonly object InspectionCacheGate = new();
    private static readonly SemaphoreSlim SaveGate = new(1, 1);
    private static SettingsSnapshot? _inspectionCacheKey;
    private static GatewayRuntimeState? _inspectionCacheValue;
    private static bool _saveInProgress;

    private sealed record SettingsSnapshot(
        string BaseUrl,
        string PreferredIps,
        bool Ipv6Enabled,
        string ApiKeyProtected,
        bool ApiKeyNeedsReentry);

    private sealed record EvaluatedGatewaySettings(
        GatewayRuntimeState State,
        string NormalizedBaseUrl,
        string NormalizedIps,
        string PlainApiKey);

    private static SettingsSnapshot CaptureSnapshotUnsafe(GatewaySettings settings) =>
        new(
            settings.BaseUrl ?? string.Empty,
            settings.PreferredIps ?? string.Empty,
            settings.Ipv6Enabled,
            settings.ApiKeyProtected ?? string.Empty,
            settings.ApiKeyNeedsReentry);

    private static SettingsSnapshot CaptureSnapshot(GatewaySettings settings)
    {
        lock (StateGate)
        {
            return CaptureSnapshotUnsafe(settings);
        }
    }

    private static void ClearInspectionCache()
    {
        lock (InspectionCacheGate)
        {
            _inspectionCacheKey = null;
            _inspectionCacheValue = null;
        }
    }

    private static GatewayRuntimeState EvaluateInspection(SettingsSnapshot snapshot)
    {
        var baseValid = GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(
            snapshot.BaseUrl,
            out var normalizedBase,
            out var baseError);
        var ipsValid = GatewayConnectionPolicy.TryNormalizePreferredIps(
            snapshot.PreferredIps,
            snapshot.Ipv6Enabled,
            out _,
            out var ipsError);
        var hasIndependentKey = false;
        string? keyError = null;
        if (snapshot.ApiKeyNeedsReentry)
        {
            keyError = "独立 API Key 已损坏";
        }
        else if (snapshot.ApiKeyProtected.Length > 0)
        {
            if (!SecretVault.IsProtected(snapshot.ApiKeyProtected))
            {
                keyError = "独立 API Key 已损坏";
            }
            else
            {
                try
                {
                    var key = SecretVault.Unprotect(GatewaySettings.ApiKeyPurpose, snapshot.ApiKeyProtected).Trim();
                    if (GatewayConnectionPolicy.IsValidIndependentApiKey(key))
                    {
                        hasIndependentKey = true;
                    }
                    else
                    {
                        keyError = "独立 API Key 格式无效";
                    }
                }
                catch (SecretProtectionException)
                {
                    keyError = "安全凭据无法解密";
                }
            }
        }
        var error = baseError ?? ipsError ?? keyError;
        var usesCustomBase = baseValid && normalizedBase.Length > 0;
        return new GatewayRuntimeState(usesCustomBase, hasIndependentKey, error, keyError);
    }

    private static EvaluatedGatewaySettings EvaluateForApply(SettingsSnapshot snapshot)
    {
        var baseValid = GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(
            snapshot.BaseUrl,
            out var normalizedBase,
            out var baseError);
        var ipsValid = GatewayConnectionPolicy.TryNormalizePreferredIps(
            snapshot.PreferredIps,
            snapshot.Ipv6Enabled,
            out var normalizedIps,
            out var ipsError);
        var plainKey = string.Empty;
        string? keyError = null;
        if (snapshot.ApiKeyNeedsReentry)
        {
            keyError = "独立 API Key 已损坏";
        }
        else if (snapshot.ApiKeyProtected.Length > 0)
        {
            if (!SecretVault.IsProtected(snapshot.ApiKeyProtected))
            {
                keyError = "独立 API Key 已损坏";
            }
            else
            {
                try
                {
                    var key = SecretVault.Unprotect(GatewaySettings.ApiKeyPurpose, snapshot.ApiKeyProtected).Trim();
                    if (GatewayConnectionPolicy.IsValidIndependentApiKey(key))
                    {
                        plainKey = key;
                    }
                    else
                    {
                        keyError = "独立 API Key 格式无效";
                    }
                }
                catch (SecretProtectionException)
                {
                    keyError = "安全凭据无法解密";
                }
            }
        }
        var error = baseError ?? ipsError ?? keyError;
        var state = new GatewayRuntimeState(
            baseValid && normalizedBase.Length > 0,
            plainKey.Length > 0,
            error,
            keyError);
        return new EvaluatedGatewaySettings(
            state,
            baseValid ? normalizedBase : string.Empty,
            ipsValid ? normalizedIps : string.Empty,
            plainKey);
    }

    private static void CacheInspection(SettingsSnapshot key, GatewayRuntimeState value)
    {
        lock (InspectionCacheGate)
        {
            _inspectionCacheKey = key;
            _inspectionCacheValue = value;
        }
    }

    public static GatewayRuntimeState Inspect(GatewaySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var snapshot = CaptureSnapshot(settings);
        lock (InspectionCacheGate)
        {
            if (_inspectionCacheKey == snapshot && _inspectionCacheValue is not null)
            {
                return _inspectionCacheValue;
            }
        }
        var result = EvaluateInspection(snapshot);
        CacheInspection(snapshot, result);
        return result;
    }

    /// <summary>把已保存设置应用到运行期策略；损坏或无法解密的独立密钥回退内置兼容配置并返回错误说明。</summary>
    public static GatewayRuntimeState ApplyFromSettings(GatewaySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        while (true)
        {
            SettingsSnapshot snapshot;
            lock (StateGate)
            {
                while (_saveInProgress)
                {
                    Monitor.Wait(StateGate);
                }
                snapshot = CaptureSnapshotUnsafe(settings);
            }
            var evaluated = EvaluateForApply(snapshot);
            lock (StateGate)
            {
                if (_saveInProgress) continue;
                if (CaptureSnapshotUnsafe(settings) != snapshot) continue;
                GatewayConnectionPolicy.Configure(
                    new GatewayConnectionOptions(
                        evaluated.NormalizedIps,
                        snapshot.Ipv6Enabled,
                        evaluated.NormalizedBaseUrl),
                    evaluated.PlainApiKey);
                CacheInspection(snapshot, evaluated.State);
                return evaluated.State;
            }
        }
    }

    /// <summary>
    /// 校验并保存网关连接设置：所有校验与 DPAPI 加密成功后才更新设置字段并调用持久化回调；
    /// 回调失败时回滚字段。独立密钥留空保留原密文，clearApiKey 清除独立密钥。
    /// </summary>
    public static async Task<GatewayRuntimeState> SaveAsync(
        GatewaySettings settings,
        string? baseUrl,
        string? preferredIps,
        bool ipv6Enabled,
        string? apiKey,
        bool clearApiKey,
        Action? persist = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!GatewayConnectionPolicy.TryNormalizeGatewayBaseUrl(baseUrl, out var normalizedBase, out var baseError))
        {
            throw new ArgumentException(baseError ?? "网关地址无效");
        }
        if (!GatewayConnectionPolicy.TryNormalizePreferredIps(
                preferredIps,
                ipv6Enabled,
                out var normalizedIps,
                out var ipsError))
        {
            throw new ArgumentException(ipsError ?? "优选 IP 无效");
        }
        var enteredKey = (apiKey ?? string.Empty).Trim();
        if (clearApiKey && enteredKey.Length > 0)
        {
            throw new ArgumentException("清除独立密钥时不能同时输入新密钥");
        }
        await SaveGate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            ct.ThrowIfCancellationRequested();
            string finalProtectedKey;
            string plainApiKey;
            if (clearApiKey)
            {
                finalProtectedKey = string.Empty;
                plainApiKey = string.Empty;
            }
            else if (enteredKey.Length > 0)
            {
                if (!GatewayConnectionPolicy.IsValidIndependentApiKey(enteredKey))
                {
                    throw new ArgumentException("密钥需为 16~256 个可见 ASCII 字符");
                }
                finalProtectedKey = await Task.Run(
                    () => SecretVault.Protect(GatewaySettings.ApiKeyPurpose, enteredKey),
                    ct).ConfigureAwait(true);
                plainApiKey = enteredKey;
            }
            else
            {
                string previousProtected;
                bool needsReentry;
                lock (StateGate)
                {
                    previousProtected = (settings.ApiKeyProtected ?? string.Empty).Trim();
                    needsReentry = settings.ApiKeyNeedsReentry;
                }
                if (needsReentry || (previousProtected.Length > 0 && !SecretVault.IsProtected(previousProtected)))
                {
                    throw new SecretProtectionException(
                        "安全凭据无法解密，请重新输入独立 API Key，或勾选“清除独立密钥”恢复内置兼容配置");
                }
                if (previousProtected.Length > 0)
                {
                    try
                    {
                        plainApiKey = await Task.Run(
                            () => SecretVault.Unprotect(GatewaySettings.ApiKeyPurpose, previousProtected).Trim(),
                            ct).ConfigureAwait(true);
                    }
                    catch (SecretProtectionException)
                    {
                        throw new SecretProtectionException(
                            "安全凭据无法解密，请重新输入独立 API Key，或勾选“清除独立密钥”恢复内置兼容配置");
                    }
                    if (!GatewayConnectionPolicy.IsValidIndependentApiKey(plainApiKey))
                    {
                        throw new ArgumentException(
                            "已保存的独立 API Key 无效，请重新输入或勾选“清除独立密钥”恢复内置兼容配置");
                    }
                    finalProtectedKey = previousProtected;
                }
                else
                {
                    finalProtectedKey = string.Empty;
                    plainApiKey = string.Empty;
                }
            }
            ct.ThrowIfCancellationRequested();
            string previousBaseUrl;
            string previousPreferredIps;
            bool previousIpv6;
            string previousProtectedKey;
            bool previousNeedsReentry;
            lock (StateGate)
            {
                previousBaseUrl = settings.BaseUrl ?? string.Empty;
                previousPreferredIps = settings.PreferredIps ?? string.Empty;
                previousIpv6 = settings.Ipv6Enabled;
                previousProtectedKey = settings.ApiKeyProtected ?? string.Empty;
                previousNeedsReentry = settings.ApiKeyNeedsReentry;
                settings.BaseUrl = normalizedBase;
                settings.PreferredIps = normalizedIps;
                settings.Ipv6Enabled = ipv6Enabled;
                settings.ApiKeyProtected = finalProtectedKey;
                settings.ApiKeyNeedsReentry = false;
                _saveInProgress = true;
            }
            var state = new GatewayRuntimeState(normalizedBase.Length > 0, plainApiKey.Length > 0, null, null);
            CacheInspection(
                new SettingsSnapshot(normalizedBase, normalizedIps, ipv6Enabled, finalProtectedKey, false),
                state);
            try
            {
                persist?.Invoke();
            }
            catch (Exception ex)
            {
                lock (StateGate)
                {
                    settings.BaseUrl = previousBaseUrl;
                    settings.PreferredIps = previousPreferredIps;
                    settings.Ipv6Enabled = previousIpv6;
                    settings.ApiKeyProtected = previousProtectedKey;
                    settings.ApiKeyNeedsReentry = previousNeedsReentry;
                    _saveInProgress = false;
                    Monitor.PulseAll(StateGate);
                }
                ClearInspectionCache();
                throw new InvalidOperationException("网关设置保存失败", ex);
            }
            lock (StateGate)
            {
                try
                {
                    GatewayConnectionPolicy.Configure(
                        new GatewayConnectionOptions(normalizedIps, ipv6Enabled, normalizedBase),
                        plainApiKey);
                    CacheInspection(
                        new SettingsSnapshot(normalizedBase, normalizedIps, ipv6Enabled, finalProtectedKey, false),
                        state);
                }
                finally
                {
                    _saveInProgress = false;
                    Monitor.PulseAll(StateGate);
                }
            }
            return state;
        }
        finally
        {
            SaveGate.Release();
        }
    }
}
