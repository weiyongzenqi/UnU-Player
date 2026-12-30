namespace UnUPlayer.App.Smb;

public sealed record SmbAddressValidation(
    string? NormalizedRoot = null,
    string? ErrorMessage = null)
{
    public bool IsValid => NormalizedRoot is not null;
}

/// <summary>
/// SMB 共享根地址与挂载内相对路径策略。
/// 共享根统一为 \\server\share；浏览路径统一为以 / 开头的挂载内相对路径（根为 /），
/// 不允许 . / .. 段、控制字符、Windows 文件名非法字符或越出共享根。
/// </summary>
public static class SmbPathPolicy
{
    public const int MaxDisplayNameChars = 200;
    public const int MaxUsernameChars = 256;
    public const int MaxPasswordChars = 4096;
    public const int MaxAddressChars = 1024;
    public const int MaxMountPathChars = 4096;
    public const int MaxSegmentChars = 255;
    private const string InvalidSegmentChars = "<>:\"|?*";

    public static SmbAddressValidation ValidateShareRoot(string? value)
    {
        var raw = value ?? string.Empty;
        if (raw.Any(char.IsControl))
        {
            return new SmbAddressValidation(ErrorMessage: "共享地址包含非法字符");
        }
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return new SmbAddressValidation(ErrorMessage: "请输入 SMB 共享地址，例如 \\\\server\\share");
        }
        if (trimmed.Length > MaxAddressChars)
        {
            return new SmbAddressValidation(ErrorMessage: "共享地址过长");
        }
        if (trimmed.Contains("://", StringComparison.Ordinal) &&
            !trimmed.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
        {
            return new SmbAddressValidation(ErrorMessage: "仅支持 SMB 共享地址，例如 \\\\server\\share");
        }

        string candidate;
        if (trimmed.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
        {
            candidate = "\\\\" + trimmed["smb://".Length..];
        }
        else if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            candidate = "\\\\" + trimmed[2..];
        }
        else if (trimmed.StartsWith("\\\\", StringComparison.Ordinal))
        {
            candidate = trimmed;
        }
        else
        {
            candidate = "\\\\" + trimmed.TrimStart('\\');
        }
        candidate = candidate.Replace('/', '\\').TrimEnd('\\');
        if (!candidate.StartsWith("\\\\", StringComparison.Ordinal) ||
            candidate.StartsWith("\\\\\\", StringComparison.Ordinal))
        {
            return new SmbAddressValidation(ErrorMessage: "共享地址格式无效，请填写 \\\\server\\share");
        }
        var parts = candidate[2..].Split('\\');
        if (parts.Length != 2)
        {
            return new SmbAddressValidation(ErrorMessage: "请填写共享根地址，例如 \\\\server\\share");
        }
        var server = parts[0];
        var share = parts[1];
        var serverError = ValidateServer(server);
        if (serverError is not null) return new SmbAddressValidation(ErrorMessage: serverError);
        var shareError = ValidateShareName(share);
        if (shareError is not null) return new SmbAddressValidation(ErrorMessage: shareError);
        return new SmbAddressValidation(NormalizedRoot: $"\\\\{server}\\{share}");
    }

    public static string NormalizeShareRootOrThrow(string? value)
    {
        var validation = ValidateShareRoot(value);
        return validation.NormalizedRoot
            ?? throw new ArgumentException(validation.ErrorMessage ?? "共享地址无效", nameof(value));
    }

    public static bool TryNormalizeMountPath(string? value, out string normalized)
    {
        normalized = "/";
        if (value is null || value.Length == 0) return true;
        if (value.Length > MaxMountPathChars) return false;
        if (value.Contains('\\') || value.Any(char.IsControl)) return false;
        var trimmed = value.TrimEnd('/');
        if (trimmed.Length == 0)
        {
            normalized = "/";
            return true;
        }
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        if (trimmed.Length > MaxMountPathChars) return false;
        var segments = trimmed[1..].Split('/');
        foreach (var segment in segments)
        {
            if (!IsValidSegment(segment)) return false;
        }
        normalized = "/" + string.Join('/', segments);
        return true;
    }

    public static string NormalizeMountPathOrThrow(string? value)
    {
        if (!TryNormalizeMountPath(value, out var normalized))
        {
            throw new ArgumentException("共享路径无效或越出当前 SMB 共享", nameof(value));
        }
        return normalized;
    }

    /// <summary>把挂载内相对路径与单个子项名称组合为规范化的挂载路径；非法名称返回 false。</summary>
    public static bool TryCombineMountPath(string? parent, string? childName, out string combined)
    {
        combined = "/";
        if (!TryNormalizeMountPath(parent, out var normalizedParent)) return false;
        if (!IsValidSegment(childName)) return false;
        var result = normalizedParent == "/" ? "/" + childName : normalizedParent + "/" + childName;
        if (result.Length > MaxMountPathChars) return false;
        combined = result;
        return true;
    }

    public static bool TryResolveUncPath(string? shareRoot, string? mountPath, out string uncPath)
    {
        uncPath = string.Empty;
        var rootValidation = ValidateShareRoot(shareRoot);
        if (!rootValidation.IsValid) return false;
        if (!TryNormalizeMountPath(mountPath, out var normalized)) return false;
        var root = rootValidation.NormalizedRoot!;
        var result = normalized == "/" ? root : root + normalized.Replace('/', '\\');
        if (result.Length > 32700) return false;
        uncPath = result;
        return true;
    }

    public static string ResolveUncPathOrThrow(string shareRoot, string? mountPath)
    {
        if (!TryResolveUncPath(shareRoot, mountPath, out var unc))
        {
            throw new ArgumentException("共享路径无效或越出当前 SMB 共享", nameof(mountPath));
        }
        return unc;
    }

    public static string? GetParentMountPath(string? currentPath)
    {
        if (!TryNormalizeMountPath(currentPath, out var normalized) || normalized == "/") return null;
        var slash = normalized.LastIndexOf('/');
        return slash <= 0 ? "/" : normalized[..slash];
    }

    public static string? ValidateDisplayName(string? value, out string normalized)
    {
        var raw = value ?? string.Empty;
        if (raw.Any(char.IsControl))
        {
            normalized = string.Empty;
            return "连接名称包含非法字符";
        }
        normalized = raw.Trim();
        if (normalized.Length == 0) return "连接名称不能为空";
        if (normalized.Length > MaxDisplayNameChars) return "连接名称过长";
        return null;
    }

    public static string? ValidateUsername(string? value, out string normalized)
    {
        var raw = value ?? string.Empty;
        if (raw.Any(char.IsControl))
        {
            normalized = string.Empty;
            return "用户名包含非法字符";
        }
        normalized = raw.Trim();
        if (normalized.Length > MaxUsernameChars) return "用户名过长";
        return null;
    }

    public static string? ValidatePassword(string? value, out string normalized)
    {
        normalized = value ?? string.Empty;
        if (normalized.Contains('\0')) return "密码包含非法字符";
        if (normalized.Length > MaxPasswordChars) return "密码过长";
        return null;
    }

    private static string? ValidateServer(string server)
    {
        if (server.Length == 0) return "共享地址缺少服务器名或 IP";
        if (server.Length > 253) return "服务器名过长";
        if (server.Contains(':'))
        {
            return "暂不支持端口或 IPv6 地址，请填写 \\\\server\\share";
        }
        if (server is "." or ".." || server.StartsWith('.') || server.EndsWith('.') ||
            server.Contains("..", StringComparison.Ordinal))
        {
            return "服务器名或 IP 无效";
        }
        foreach (var ch in server)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'))
            {
                return "服务器名或 IP 无效";
            }
        }
        return null;
    }

    private static string? ValidateShareName(string share)
    {
        if (share.Length == 0) return "共享地址缺少共享名";
        if (share.Length > 128) return "共享名过长";
        if (share is "." or "..") return "共享名无效";
        if (share != share.Trim()) return "共享名不能以空格开头或结尾";
        foreach (var ch in share)
        {
            if (char.IsControl(ch) || InvalidSegmentChars.Contains(ch) || ch is '/' or '\\')
            {
                return "共享名包含非法字符";
            }
        }
        return null;
    }

    private static bool IsValidSegment(string? segment)
    {
        if (string.IsNullOrEmpty(segment)) return false;
        if (segment.Length > MaxSegmentChars) return false;
        if (segment is "." or "..") return false;
        if (segment.EndsWith(' ') || segment.EndsWith('.')) return false;
        foreach (var ch in segment)
        {
            if (char.IsControl(ch) || InvalidSegmentChars.Contains(ch) || ch is '/' or '\\')
            {
                return false;
            }
        }
        return true;
    }
}
