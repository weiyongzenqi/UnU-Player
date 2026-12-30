namespace UnUPlayer.App.Library;

/// <summary>在线刮削触发模式，语义与 Android ScrapeTriggerMode 对齐。</summary>
internal static class LibraryScrapeTrigger
{
    public const string Lazy = "LAZY";
    public const string ScanAll = "SCAN_ALL";
    public const string ScanAnchorOnly = "SCAN_ANCHOR_ONLY";

    /// <summary>空值/旧配置迁移到 LAZY；旧版 ScrapeAnchorsAfterScan=true 映射为扫描后基础补。</summary>
    public static string Normalize(string? value, bool legacyScrapeAfterScan)
    {
        var mode = (value ?? string.Empty).Trim().ToUpperInvariant();
        return mode switch
        {
            Lazy => Lazy,
            ScanAll => ScanAll,
            ScanAnchorOnly => ScanAnchorOnly,
            _ => legacyScrapeAfterScan ? ScanAnchorOnly : Lazy,
        };
    }

    public static bool RunsAfterScan(string? normalized) => normalized is ScanAll or ScanAnchorOnly;

    public static bool IsScanAll(string? normalized) => normalized == ScanAll;
}
