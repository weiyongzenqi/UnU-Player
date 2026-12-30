using System.Net;
using System.Text;

namespace UnUPlayer.App.Network;

/// <summary>运行期网关连接选项：自定义基础地址、手动优选 IP 与 IPv6 开关。</summary>
public sealed record GatewayConnectionOptions(
    string PreferredIps = "",
    bool Ipv6Enabled = false,
    string GatewayBaseUrl = "");

/// <summary>一次读取即可获得完整一致的网关运行期快照（选项与独立密钥同时生效）。</summary>
public sealed record GatewayRuntimeSnapshot(
    GatewayConnectionOptions Options,
    string ApiKey,
    long Version = 0)
{
    /// <summary>避免诊断日志或异常插值意外输出明文 API Key。</summary>
    public override string ToString() =>
        $"GatewayRuntimeSnapshot {{ Options = {Options}, ApiKey = <redacted>, Version = {Version} }}";
}

/// <summary>
/// 网关连接策略与纯校验规则：自定义网关地址只允许 HTTPS origin 与可选路径前缀；
/// 优选 IP 只接受数字单播地址；运行期状态以不可变快照原子发布。
/// </summary>
public static class GatewayConnectionPolicy
{
    public const int MaxBaseUrlChars = 512;
    public const int MaxPreferredIpsChars = 2048;
    public const int MaxPreferredIpCount = 8;
    public const int MinIndependentApiKeyChars = 16;
    public const int MaxIndependentApiKeyChars = 256;

    private const string Scheme = "https://";
    private static readonly char[] PreferredIpSeparators = [' ', '\t', '\r', '\n', ',', ';', '，'];

    private static readonly object ConfigureGate = new();
    private static GatewayRuntimeSnapshot _snapshot = new(new GatewayConnectionOptions(), string.Empty);
    private static long _snapshotVersion;

    /// <summary>一次读取获得同一切换代次的选项与独立密钥（网关传输应优先使用此快照）。</summary>
    public static GatewayRuntimeSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>仅供单值读取；需要同时使用选项与密钥时必须读取 <see cref="Snapshot"/>。</summary>
    public static GatewayConnectionOptions Current => Snapshot.Options;

    /// <summary>仅供单值读取；需要同时使用选项与密钥时必须读取 <see cref="Snapshot"/>。</summary>
    public static string ApiKeyOverride => Snapshot.ApiKey;

    public static void Configure(GatewayConnectionOptions options, string? apiKey)
    {
        ArgumentNullException.ThrowIfNull(options);
        var normalizedBaseUrl = NormalizeGatewayBaseUrl(options.GatewayBaseUrl);
        var normalizedIps = NormalizePreferredIps(options.PreferredIps, options.Ipv6Enabled);
        var key = (apiKey ?? string.Empty).Trim();
        if (key.Length > 0 && !IsValidIndependentApiKey(key))
        {
            throw new ArgumentException("密钥需为 16~256 个可见 ASCII 字符", nameof(apiKey));
        }
        lock (ConfigureGate)
        {
            var version = ++_snapshotVersion;
            Volatile.Write(
                ref _snapshot,
                new GatewayRuntimeSnapshot(
                    new GatewayConnectionOptions(normalizedIps, options.Ipv6Enabled, normalizedBaseUrl),
                    key,
                    version));
        }
    }

    internal static void ResetForTests()
    {
        lock (ConfigureGate)
        {
            var version = ++_snapshotVersion;
            Volatile.Write(
                ref _snapshot,
                new GatewayRuntimeSnapshot(new GatewayConnectionOptions(), string.Empty, version));
        }
    }

    /// <summary>把内置模块根地址替换为自定义网关基础地址 + 内置模块路径；空地址保持内置默认。</summary>
    public static string ResolveModuleUrl(string builtinUrl, string modulePath) =>
        ResolveModuleUrl(Snapshot, builtinUrl, modulePath);

    /// <summary>按指定运行期快照解析模块地址，保证选项与密钥来自同一切换代次。</summary>
    public static string ResolveModuleUrl(GatewayRuntimeSnapshot snapshot, string builtinUrl, string modulePath)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(builtinUrl);
        ArgumentNullException.ThrowIfNull(modulePath);
        if (modulePath.Length == 0 || modulePath[0] != '/')
        {
            throw new ArgumentException("模块路径必须以 / 开头", nameof(modulePath));
        }
        var custom = snapshot.Options.GatewayBaseUrl;
        return custom.Length == 0 ? builtinUrl : custom.TrimEnd('/') + modulePath;
    }

    public static bool IsValidIndependentApiKey(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length is >= MinIndependentApiKeyChars and <= MaxIndependentApiKeyChars &&
               trimmed.All(ch => ch is >= '!' and <= '~');
    }

    public static string NormalizeGatewayBaseUrl(string? raw)
    {
        if (!TryNormalizeGatewayBaseUrl(raw, out var normalized, out var error))
        {
            throw new ArgumentException(error ?? "网关地址无效");
        }
        return normalized;
    }

    /// <summary>
    /// 校验并规范化自定义网关基础地址：留空使用内置网关；仅允许 HTTPS origin 与可选路径前缀，
    /// 拒绝账号密码、查询串、片段、反斜杠、连续斜杠及编码点/斜杠/百分号。
    /// </summary>
    public static bool TryNormalizeGatewayBaseUrl(string? raw, out string normalized, out string? error)
    {
        normalized = string.Empty;
        error = null;
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0) return true;
        if (trimmed.Length > MaxBaseUrlChars)
        {
            error = $"网关地址不能超过 {MaxBaseUrlChars} 个字符";
            return false;
        }
        if (trimmed.Any(ch => char.IsWhiteSpace(ch) || ch < 0x20 || ch == 0x7F))
        {
            error = "网关地址不能包含空白或控制字符";
            return false;
        }
        if (trimmed.Contains('\\'))
        {
            error = "网关地址不能包含反斜杠";
            return false;
        }
        if (!trimmed.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
        {
            error = "网关地址必须使用 https://";
            return false;
        }
        var afterScheme = trimmed[Scheme.Length..];
        if (afterScheme.Length == 0 || afterScheme[0] == '/' || afterScheme[0] == '?')
        {
            error = "网关地址缺少主机名";
            return false;
        }
        var authorityEnd = afterScheme.IndexOfAny(['/', '?', '#']);
        var rawAuthority = authorityEnd >= 0 ? afterScheme[..authorityEnd] : afterScheme;
        if (rawAuthority.Contains('@'))
        {
            error = "网关地址不能包含账号或密码";
            return false;
        }
        if (rawAuthority.Contains('%'))
        {
            error = "网关地址主机格式无效";
            return false;
        }
        var slashIndex = afterScheme.IndexOf('/');
        var rawPath = slashIndex >= 0 ? afterScheme[(slashIndex + 1)..] : string.Empty;
        if (rawPath.Length > 0)
        {
            if (rawPath.StartsWith('/') || rawPath.Contains("//"))
            {
                error = "网关地址路径不能包含连续斜杠";
                return false;
            }
            if (!ValidateGatewayBasePath(rawPath, out error)) return false;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            error = "网关地址格式无效";
            return false;
        }
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "网关地址必须使用 https://";
            return false;
        }
        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "网关地址缺少主机名";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "网关地址不能包含账号或密码";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.Query) || trimmed.Contains('?') || trimmed.Contains('#'))
        {
            error = "网关地址不能包含查询参数或片段";
            return false;
        }
        if (!ValidateGatewayHost(parsed.Host, out error)) return false;
        normalized = trimmed.TrimEnd('/');
        return true;
    }

    private static bool ValidateGatewayHost(string host, out string? error)
    {
        error = null;
        var literal = host.Length >= 2 && host[0] == '[' && host[^1] == ']'
            ? host[1..^1]
            : host;
        if (!IPAddress.TryParse(literal, out var address)) return true;
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (!IsAllowedIpv6Unicast(address))
            {
                error = "网关地址主机不能使用非单播 IPv6 地址";
                return false;
            }
            return true;
        }
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4 || address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) ||
            IsIpv4Multicast(bytes) || IsIpv4LinkLocal(bytes))
        {
            error = "网关地址主机不能使用非单播 IPv4 地址";
            return false;
        }
        return true;
    }

    private static bool ValidateGatewayBasePath(string rawPath, out string? error)
    {
        error = null;
        var withoutTrailingSlash = rawPath.EndsWith('/') ? rawPath[..^1] : rawPath;
        if (withoutTrailingSlash.Split('/').Any(segment => segment is "." or ".."))
        {
            error = "网关地址路径不能包含 . 或 ..";
            return false;
        }
        var index = 0;
        while (index < rawPath.Length)
        {
            var ch = rawPath[index];
            if (ch == '%')
            {
                if (index + 2 >= rawPath.Length)
                {
                    error = "网关地址包含无效的百分号编码";
                    return false;
                }
                var high = HexValue(rawPath[index + 1]);
                var low = HexValue(rawPath[index + 2]);
                if (high < 0 || low < 0)
                {
                    error = "网关地址包含无效的百分号编码";
                    return false;
                }
                var decoded = (high << 4) | low;
                var allowed = decoded >= 0x80 ||
                              (decoded is >= 0x21 and <= 0x7E &&
                               decoded != '%' && decoded != '.' && decoded != '/' && decoded != '\\');
                if (!allowed)
                {
                    error = "网关地址路径不能包含编码的点、斜杠、反斜杠、百分号或控制字符";
                    return false;
                }
                index += 3;
            }
            else
            {
                var code = (int)ch;
                if (code < 0x21 || code == 0x7F)
                {
                    error = "网关地址不能包含控制字符";
                    return false;
                }
                index++;
            }
        }
        return true;
    }

    private static int HexValue(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => -1,
    };

    public static string NormalizePreferredIps(string? raw, bool ipv6Enabled)
    {
        if (!TryNormalizePreferredIps(raw, ipv6Enabled, out var normalized, out var error))
        {
            throw new ArgumentException(error ?? "优选 IP 无效");
        }
        return normalized;
    }

    /// <summary>
    /// 规范化手动优选 IP：最多 8 个数字单播地址，按输入顺序换行输出；拒绝域名、端口、
    /// 区域标识、通配/组播/链路本地地址，以及未启用 IPv6 时的 IPv6 地址。
    /// </summary>
    public static bool TryNormalizePreferredIps(
        string? raw,
        bool ipv6Enabled,
        out string normalized,
        out string? error)
    {
        normalized = string.Empty;
        error = null;
        var text = raw ?? string.Empty;
        if (text.Length > MaxPreferredIpsChars)
        {
            error = "优选 IP 内容过长";
            return false;
        }
        if (string.IsNullOrWhiteSpace(text)) return true;
        var tokens = text.Trim()
            .Split(PreferredIpSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (tokens.Count > MaxPreferredIpCount)
        {
            error = $"最多填写 {MaxPreferredIpCount} 个 IP";
            return false;
        }
        var result = new List<string>(tokens.Count);
        foreach (var input in tokens)
        {
            var token = input.Length >= 2 && input[0] == '[' && input[^1] == ']'
                ? input[1..^1]
                : input;
            string canonical;
            if (token.Contains(':'))
            {
                if (token.Any(ch => !Uri.IsHexDigit(ch) && ch != ':' && ch != '.'))
                {
                    error = "IPv6 地址格式无效，不接受域名、端口或区域标识";
                    return false;
                }
                if (token.Count(ch => ch == ':') == 1 && token.Contains('.'))
                {
                    error = "请输入数字 IP，不接受域名、URL 或端口";
                    return false;
                }
                if (!IPAddress.TryParse(token, out var address) ||
                    address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 ||
                    !IsAllowedIpv6Unicast(address))
                {
                    error = "请填写可连接的单播 IP";
                    return false;
                }
                if (!ipv6Enabled)
                {
                    error = "包含 IPv6 地址，请先启用 IPv6";
                    return false;
                }
                canonical = address.ToString();
            }
            else
            {
                var parts = token.Split('.');
                if (parts.Length != 4 || parts.Any(part =>
                        part.Length == 0 || part.Length > 3 ||
                        part.Any(ch => !char.IsAsciiDigit(ch)) ||
                        (part.Length > 1 && part[0] == '0') ||
                        !int.TryParse(part, out var value) || value is < 0 or > 255))
                {
                    error = "请输入数字 IP，不接受域名、URL 或端口";
                    return false;
                }
                var bytes = parts.Select(part => (byte)int.Parse(part)).ToArray();
                var address = new IPAddress(bytes);
                if (address.Equals(IPAddress.Any) ||
                    address.Equals(IPAddress.Broadcast) ||
                    IsIpv4Multicast(bytes) ||
                    IsIpv4LinkLocal(bytes))
                {
                    error = "请填写可连接的单播 IP";
                    return false;
                }
                canonical = address.ToString();
            }
            if (!result.Contains(canonical, StringComparer.Ordinal))
            {
                result.Add(canonical);
            }
        }
        normalized = string.Join('\n', result);
        return true;
    }

    private static bool IsAllowedIpv6Unicast(IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return false;
        if (address.IsIPv4MappedToIPv6)
        {
            var mapped = address.MapToIPv4();
            var bytes = mapped.GetAddressBytes();
            return !mapped.Equals(IPAddress.Any) &&
                   !mapped.Equals(IPAddress.Broadcast) &&
                   !IsIpv4Multicast(bytes) &&
                   !IsIpv4LinkLocal(bytes);
        }
        var addressBytes = address.GetAddressBytes();
        if (addressBytes.Take(12).All(value => value == 0))
        {
            // IPv4-compatible 过渡地址（::/96）除 IPv6 loopback 外不再接受，避免内嵌非单播 IPv4。
            return address.Equals(IPAddress.IPv6Loopback);
        }
        return !address.Equals(IPAddress.IPv6Any) &&
               !address.IsIPv6Multicast &&
               !address.IsIPv6LinkLocal;
    }

    private static bool IsIpv4Multicast(byte[] bytes) => bytes[0] is >= 224 and <= 239;

    private static bool IsIpv4LinkLocal(byte[] bytes) => bytes[0] == 169 && bytes[1] == 254;
}
