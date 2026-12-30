using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using UnUPlayer.App.Player;

namespace UnUPlayer.App.Services;

public sealed record SubtitleFontFace(string Family, string FullName, string FileName);

public sealed record SubtitleFontImportResult(string Path, IReadOnlyList<SubtitleFontFace> Faces);

public sealed record SubtitleFontClearResult(int Removed, IReadOnlyList<string> FailedFileNames)
{
    public bool HasFailures => FailedFileNames.Count > 0;
}

/// <summary>
/// 字幕字体私有存储：校验源文件、受限复制到同目录唯一 .part、解析字体 family 后原子发布。
/// 导入目录固定为数据根 fonts/；列表与清理只处理自有常规文件，链接与未知文件一律不动。
/// </summary>
public sealed class SubtitleFontStore
{
    public const long DefaultMaxBytes = 64L * 1024L * 1024L;
    public const int MaxTtcFaces = 64;
    public const int MaxStemLength = 80;
    private const int MaxSfntTables = 4096;
    private const int MaxNameRecords = 4096;
    private const int MaxNameBytes = 4096;
    private const int MaxTotalNameRecords = 16384;
    private const long MaxTotalNameBytes = 2L * 1024L * 1024L;
    private const int CopyBufferSize = 64 * 1024;
    private const string PartPrefix = ".font-import-";
    private static readonly TimeSpan OrphanPartMinAge = TimeSpan.FromMinutes(5);
    private static readonly string[] SupportedExtensions = ["ttf", "otf", "ttc"];
    private static readonly Regex InvalidFileNameChars = new("[<>:\"/\\\\|?*\\p{Cc}]", RegexOptions.Compiled);
    private static readonly Regex WindowsReservedName = new(
        "^(CON|PRN|AUX|NUL|CLOCK\\$|CONIN\\$|CONOUT\\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:[ .].*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OwnedFontFileName = new(
        "^.+?-[0-9a-fA-F]{12}\\.(ttf|otf|ttc)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF32Encoding StrictUtf32Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true);
    private static readonly object OperationLock = new();

    private readonly long _maxBytes;
    private readonly string _directory;

    public SubtitleFontStore(string? root = null, long maxBytes = DefaultMaxBytes)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        _maxBytes = maxBytes;
        _directory = NormalizeDirectory(root ?? AppPaths.SubtitleFontsDir);
    }

    public string DirectoryPath => _directory;

    /// <summary>当前设置是否应把数据根 fonts/ 作为 mpv sub-fonts-dir；未初始化数据根或未启用时返回空字符串。</summary>
    public static string ResolveMpvDirectory(SubtitleSettings settings)
    {
        if (!settings.UseImportedFonts || string.IsNullOrWhiteSpace(AppPaths.DataRoot))
        {
            return string.Empty;
        }
        return AppPaths.SubtitleFontsDir;
    }

    public IReadOnlyList<SubtitleFontFace> ListImportedFonts()
    {
        lock (OperationLock)
        {
            EnsureDirectory();
            CleanupOrphanParts();
            var faces = new List<SubtitleFontFace>();
            foreach (var path in Directory.EnumerateFiles(_directory))
            {
                if (!IsSafeRegularFile(path)) continue;
                var name = Path.GetFileName(path);
                var extension = ExtensionOf(path);
                if (!SupportedExtensions.Contains(extension, StringComparer.Ordinal) ||
                    !OwnedFontFileName.IsMatch(name))
                {
                    continue;
                }
                try
                {
                    faces.AddRange(ParseFontFaces(path, name));
                }
                catch
                {
                    // 损坏或非字体文件不阻断其它字体展示，也不在列表中暴露。
                }
            }
            return faces
                .DistinctBy(face => face.Family, StringComparer.OrdinalIgnoreCase)
                .OrderBy(face => face.Family, StringComparer.OrdinalIgnoreCase)
                .ThenBy(face => face.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public SubtitleFontImportResult ImportFont(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("字体文件路径不能为空", nameof(sourcePath));
        }
        lock (OperationLock)
        {
            EnsureDirectory();
            CleanupOrphanParts();
            var source = ValidateSource(sourcePath, out var extension, out _);
            var sourceName = Path.GetFileName(source);
            string? partPath = null;
            try
            {
                partPath = Path.Combine(_directory, PartPrefix + Guid.NewGuid().ToString("N") + ".part");
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long copied = 0;
                using (var input = new FileStream(
                           source,
                           FileMode.Open,
                           FileAccess.Read,
                           FileShare.Read,
                           CopyBufferSize,
                           FileOptions.SequentialScan))
                using (var output = new FileStream(
                           partPath,
                           FileMode.CreateNew,
                           FileAccess.Write,
                           FileShare.None,
                           CopyBufferSize,
                           FileOptions.SequentialScan))
                {
                    var buffer = new byte[CopyBufferSize];
                    while (true)
                    {
                        var read = input.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        copied += read;
                        if (copied > _maxBytes)
                        {
                            throw new InvalidDataException("字体文件超过 64 MiB 限制");
                        }
                        sha256.AppendData(buffer, 0, read);
                        output.Write(buffer, 0, read);
                    }
                    output.Flush(flushToDisk: true);
                }
                if (copied == 0)
                {
                    throw new InvalidDataException("字体文件为空");
                }

                var parsedFaces = ParseFontFaces(partPath, sourceName);
                if (parsedFaces.Count == 0)
                {
                    throw new InvalidDataException("文件中未找到可用字体");
                }
                var digest = Convert.ToHexString(sha256.GetHashAndReset()).ToLowerInvariant();
                var stem = SanitizeFontFileStem(Path.GetFileNameWithoutExtension(source));
                var targetName = $"{stem}-{digest[..12]}.{extension}";
                var target = CheckContainedTarget(targetName);
                if (File.Exists(target))
                {
                    if (!IsSafeRegularFile(target) || !FileMatchesHash(target, digest))
                    {
                        throw new InvalidOperationException("目标字体文件冲突，已拒绝覆盖");
                    }
                    File.Delete(partPath);
                }
                else
                {
                    try
                    {
                        File.Move(partPath, target, overwrite: false);
                    }
                    catch (IOException) when (File.Exists(target))
                    {
                        if (!IsSafeRegularFile(target) || !FileMatchesHash(target, digest))
                        {
                            throw new InvalidOperationException("目标字体文件冲突，已拒绝覆盖");
                        }
                        File.Delete(partPath);
                    }
                }
                partPath = null;
                var publishedFaces = parsedFaces
                    .Select(face => face with { FileName = targetName })
                    .ToList();
                return new SubtitleFontImportResult(target, publishedFaces);
            }
            finally
            {
                if (partPath is not null)
                {
                    try
                    {
                        if (File.Exists(partPath)) File.Delete(partPath);
                    }
                    catch
                    {
                        // 失败清理不掩盖原始异常；下次列表/导入会清理遗留 .part。
                    }
                }
            }
        }
    }

    /// <summary>尽力清除自有导入字体与遗留 .part，不触碰未知字体、其它文件或链接；失败项按文件收集返回。</summary>
    public SubtitleFontClearResult ClearImportedFonts()
    {
        lock (OperationLock)
        {
            if (!Directory.Exists(_directory))
            {
                if (File.Exists(_directory) || IsReparsePoint(_directory))
                {
                    throw new InvalidOperationException("字体存储路径不是安全目录");
                }
                return new SubtitleFontClearResult(0, []);
            }
            EnsureDirectory();
            var removed = 0;
            var failed = new List<string>();
            foreach (var path in Directory.EnumerateFiles(_directory))
            {
                if (!IsSafeRegularFile(path)) continue;
                var name = Path.GetFileName(path);
                var isOwnedFont = SupportedExtensions.Contains(ExtensionOf(path), StringComparer.Ordinal) &&
                    OwnedFontFileName.IsMatch(name);
                var isOwnedPart = name.StartsWith(PartPrefix, StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
                if (!isOwnedFont && !isOwnedPart) continue;
                try
                {
                    File.Delete(path);
                    removed++;
                }
                catch (Exception ex)
                {
                    failed.Add(name);
                    AppLog.Warn($"删除导入字体文件失败: {ex.GetType().Name}");
                }
            }
            return new SubtitleFontClearResult(removed, failed);
        }
    }

    internal static IReadOnlyList<SubtitleFontFace> ParseFontFaces(string path, string? fileName = null)
    {
        var displayName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(path) : fileName;
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.RandomAccess);
        var fileLength = stream.Length;
        if (fileLength <= 0 || fileLength > DefaultMaxBytes)
        {
            throw new InvalidDataException("字体文件为空或超过 64 MiB 限制");
        }
        if (fileLength < 12)
        {
            throw new InvalidDataException("字体文件格式无效");
        }
        var header = ReadBytes(stream, fileLength, 0, 12);
        var offsets = TagEquals(header, 0, "ttcf")
            ? ReadTtcOffsets(stream, fileLength, header)
            : [0L];
        var faces = new List<SubtitleFontFace>();
        var budget = new NameParseBudget();
        foreach (var offset in offsets)
        {
            faces.AddRange(ParseSfnt(stream, fileLength, offset, displayName, budget));
        }
        var distinct = faces
            .DistinctBy(
                face => $"{face.Family.ToLowerInvariant()}\u0000{face.FullName.ToLowerInvariant()}",
                StringComparer.Ordinal)
            .ToList();
        if (distinct.Count == 0)
        {
            throw new InvalidDataException("文件中未找到可用字体");
        }
        return distinct;
    }

    private static IReadOnlyList<SubtitleFontFace> ParseSfnt(
        FileStream stream,
        long fileLength,
        long offset,
        string fileName,
        NameParseBudget budget)
    {
        RequireRange(offset, 12, fileLength);
        var header = ReadBytes(stream, fileLength, offset, 12);
        if (!TagEquals(header, 0, "\u0000\u0001\u0000\u0000") &&
            !TagEquals(header, 0, "OTTO") &&
            !TagEquals(header, 0, "true"))
        {
            throw new InvalidDataException("不支持的字体格式");
        }
        var tableCount = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
        if (tableCount is < 1 or > MaxSfntTables)
        {
            throw new InvalidDataException("字体表数量异常");
        }
        var directoryLength = 12L + tableCount * 16L;
        RequireRange(offset, directoryLength, fileLength);
        var directory = ReadBytes(stream, fileLength, offset + 12, tableCount * 16);
        long nameOffset = -1;
        long nameLength = -1;
        for (var i = 0; i < tableCount; i++)
        {
            var record = directory.AsSpan(i * 16, 16);
            var tableTag = Encoding.Latin1.GetString(record[..4]);
            var tableOffset = BinaryPrimitives.ReadUInt32BigEndian(record[8..12]);
            var tableLength = BinaryPrimitives.ReadUInt32BigEndian(record[12..16]);
            RequireRange(tableOffset, tableLength, fileLength);
            if (tableTag == "name")
            {
                nameOffset = tableOffset;
                nameLength = tableLength;
            }
        }
        if (nameOffset < 0 || nameLength < 0)
        {
            throw new InvalidDataException("字体缺少 name 表");
        }
        return ParseNameTable(stream, fileLength, nameOffset, nameLength, fileName, budget);
    }

    private static IReadOnlyList<SubtitleFontFace> ParseNameTable(
        FileStream stream,
        long fileLength,
        long tableOffset,
        long tableLength,
        string fileName,
        NameParseBudget budget)
    {
        if (tableLength < 6)
        {
            throw new InvalidDataException("字体 name 表格式无效");
        }
        RequireRange(tableOffset, tableLength, fileLength);
        var header = ReadBytes(stream, fileLength, tableOffset, 6);
        var recordCount = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(2, 2));
        var stringOffset = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4, 2));
        if (recordCount is < 1 or > MaxNameRecords)
        {
            throw new InvalidDataException("字体名称记录数量异常");
        }
        var recordsLength = 6L + recordCount * 12L;
        if (recordsLength > tableLength)
        {
            throw new InvalidDataException("字体 name 表越界");
        }
        if (stringOffset < recordsLength || stringOffset > tableLength)
        {
            throw new InvalidDataException("字体 name 表字符串偏移无效");
        }
        if (recordCount > MaxTotalNameRecords - budget.RecordsScanned)
        {
            throw new InvalidDataException("字体名称表超出解析预算");
        }
        budget.RecordsScanned += recordCount;
        var records = ReadBytes(stream, fileLength, tableOffset + 6, recordCount * 12);
        var candidates = new List<NameCandidate>();
        for (var i = 0; i < recordCount; i++)
        {
            var record = records.AsSpan(i * 12, 12);
            var platform = BinaryPrimitives.ReadUInt16BigEndian(record[0..2]);
            var encoding = BinaryPrimitives.ReadUInt16BigEndian(record[2..4]);
            var language = BinaryPrimitives.ReadUInt16BigEndian(record[4..6]);
            var nameId = BinaryPrimitives.ReadUInt16BigEndian(record[6..8]);
            var length = BinaryPrimitives.ReadUInt16BigEndian(record[8..10]);
            var relativeOffset = BinaryPrimitives.ReadUInt16BigEndian(record[10..12]);
            if (nameId != 1 && nameId != 4 && nameId != 16) continue;
            if (length == 0 || length > MaxNameBytes) continue;
            var stringAreaStart = tableOffset + stringOffset;
            var stringStart = stringAreaStart + relativeOffset;
            var tableEnd = tableOffset + tableLength;
            if (stringStart < stringAreaStart || stringStart > tableEnd - length) continue;
            if (stringStart > fileLength - length) continue;
            if (budget.NameBytesRead + length > MaxTotalNameBytes)
            {
                throw new InvalidDataException("字体名称表超出解析预算");
            }
            budget.NameBytesRead += length;
            var bytes = ReadBytes(stream, fileLength, stringStart, length);
            var value = DecodeName(platform, encoding, bytes);
            if (value is not null)
            {
                candidates.Add(new NameCandidate(nameId, language, platform, value));
            }
        }
        var familyCandidates = candidates
            .Where(candidate => (candidate.NameId == 1 || candidate.NameId == 16) &&
                candidate.Value.Length <= SubtitleStyle.MaxFontLength)
            .ToList();
        var family = ChooseName(familyCandidates, 16) ?? ChooseName(familyCandidates, 1);
        if (family is null)
        {
            if (candidates.Any(candidate => candidate.NameId is 1 or 16))
            {
                throw new InvalidDataException("字体 family 名称过长");
            }
            throw new InvalidDataException("字体缺少 family 名称");
        }
        var fullName = ChooseName(candidates, 4) ?? family;
        return [new SubtitleFontFace(family, fullName, fileName)];
    }

    private static IReadOnlyList<long> ReadTtcOffsets(FileStream stream, long fileLength, byte[] header)
    {
        RequireRange(0, 12, fileLength);
        var count = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4));
        if (count is < 1 or > MaxTtcFaces)
        {
            throw new InvalidDataException("字体集合数量异常");
        }
        var offsetsBytesLength = checked((int)(count * 4));
        RequireRange(12, offsetsBytesLength, fileLength);
        var offsetsBytes = ReadBytes(stream, fileLength, 12, offsetsBytesLength);
        var offsets = new List<long>(checked((int)count));
        for (var i = 0; i < count; i++)
        {
            offsets.Add(BinaryPrimitives.ReadUInt32BigEndian(offsetsBytes.AsSpan(i * 4, 4)));
        }
        return offsets;
    }

    private static string? ChooseName(List<NameCandidate> candidates, ushort nameId)
    {
        NameCandidate? best = null;
        foreach (var candidate in candidates)
        {
            if (candidate.NameId != nameId) continue;
            if (best is null || CompareCandidate(candidate, best.Value) < 0)
            {
                best = candidate;
            }
        }
        return best?.Value;
    }

    private static int CompareCandidate(NameCandidate left, NameCandidate right)
    {
        var languageCompare = LanguageRank(left.Language).CompareTo(LanguageRank(right.Language));
        if (languageCompare != 0) return languageCompare;
        return PlatformRank(left.Platform).CompareTo(PlatformRank(right.Platform));
    }

    private static int LanguageRank(ushort language) =>
        language switch
        {
            0x0409 => 0,
            0 => 1,
            _ => 2,
        };

    private static int PlatformRank(ushort platform) =>
        platform is 3 or 0 ? 0 : 1;

    internal static string? DecodeName(ushort platform, ushort encoding, byte[] bytes)
    {
        string value;
        try
        {
            value = platform switch
            {
                0 => Encoding.BigEndianUnicode.GetString(bytes),
                3 when encoding == 10 => StrictUtf32Be.GetString(bytes),
                3 => Encoding.BigEndianUnicode.GetString(bytes),
                2 => encoding switch
                {
                    0 => Encoding.ASCII.GetString(bytes),
                    1 => Encoding.BigEndianUnicode.GetString(bytes),
                    2 => Encoding.Latin1.GetString(bytes),
                    _ => Encoding.Latin1.GetString(bytes),
                },
                1 => DecodeMacRoman(bytes),
                _ => StrictUtf8.GetString(bytes),
            };
        }
        catch
        {
            return null;
        }
        value = value.Replace('\0', ' ').Trim();
        if (value.Length == 0) return null;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsControl(ch)) return null;
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1])) return null;
                i++;
                continue;
            }
            if (char.IsLowSurrogate(ch)) return null;
        }
        return value;
    }

    private static string DecodeMacRoman(byte[] bytes)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            var value = bytes[i];
            chars[i] = value < 0x80 ? (char)value : MacRomanHigh[value - 0x80];
        }
        return new string(chars);
    }

    private const string MacRomanHigh =
        "\u00C4\u00C5\u00C7\u00C9\u00D1\u00D6\u00DC\u00E1" +
        "\u00E0\u00E2\u00E4\u00E3\u00E5\u00E7\u00E9\u00E8" +
        "\u00EA\u00EB\u00ED\u00EC\u00EE\u00EF\u00F1\u00F3" +
        "\u00F2\u00F4\u00F6\u00F5\u00FA\u00F9\u00FB\u00FC" +
        "\u2020\u00B0\u00A2\u00A3\u00A7\u2022\u00B6\u00DF" +
        "\u00AE\u00A9\u2122\u00B4\u00A8\u2260\u00C6\u00D8" +
        "\u221E\u00B1\u2264\u2265\u00A5\u00B5\u2202\u03A3" +
        "\u220F\u03C0\u222B\u00AA\u00BA\u03A9\u00E6\u00F8" +
        "\u00BF\u00A1\u00AC\u221A\u0192\u2248\u2206\u00AB" +
        "\u00BB\u2026\u00A0\u00C0\u00C3\u00D5\u0152\u0153" +
        "\u2013\u2014\u201C\u201D\u2018\u2019\u00F7\u25CA" +
        "\u00FF\u0178\u2044\u20AC\u2039\u203A\uFB01\uFB02" +
        "\u2021\u00B7\u201A\u201E\u2030\u00C2\u00CA\u00C1" +
        "\u00CB\u00C8\u00CD\u00CE\u00CF\u00CC\u00D3\u00D4" +
        "\uF8FF\u00D2\u00DA\u00DB\u00D9\u0131\u02C6\u02DC" +
        "\u00AF\u02D8\u02D9\u02DA\u00B8\u02DD\u02DB\u02C7";

    private static string ValidateSource(string sourcePath, out string extension, out long fileLength)
    {
        var normalized = Path.GetFullPath(sourcePath);
        extension = ExtensionOf(normalized);
        if (!SupportedExtensions.Contains(extension, StringComparer.Ordinal))
        {
            throw new InvalidDataException("仅支持 .ttf、.otf、.ttc 字体文件");
        }
        if (!IsSafeRegularFile(normalized))
        {
            throw new InvalidDataException("所选路径不是常规字体文件");
        }
        fileLength = new FileInfo(normalized).Length;
        if (fileLength <= 0 || fileLength > DefaultMaxBytes)
        {
            throw new InvalidDataException("字体文件为空或超过 64 MiB 限制");
        }
        return normalized;
    }

    private static string NormalizeDirectory(string root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("字体目录不能为空", nameof(root));
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    private void EnsureDirectory()
    {
        if (Directory.Exists(_directory))
        {
            if (!IsSafeDirectory(_directory))
            {
                throw new InvalidOperationException("字体存储路径不是安全目录");
            }
            return;
        }
        if (File.Exists(_directory) || IsReparsePoint(_directory))
        {
            throw new InvalidOperationException("字体存储路径不是安全目录");
        }
        Directory.CreateDirectory(_directory);
        if (!IsSafeDirectory(_directory))
        {
            throw new InvalidOperationException("字体存储路径不是安全目录");
        }
    }

    private void CleanupOrphanParts()
    {
        foreach (var path in Directory.EnumerateFiles(_directory))
        {
            if (!IsSafeRegularFile(path)) continue;
            var name = Path.GetFileName(path);
            if (!name.StartsWith(PartPrefix, StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || DateTime.UtcNow - info.LastWriteTimeUtc < OrphanPartMinAge) continue;
                File.Delete(path);
            }
            catch
            {
                // 遗留临时文件清理失败不阻断列表/导入。
            }
        }
    }

    private string CheckContainedTarget(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName ||
            WindowsReservedName.IsMatch(fileName))
        {
            throw new InvalidDataException("字体目标路径越界或文件名无效");
        }
        var target = Path.GetFullPath(Path.Combine(_directory, fileName));
        var parent = Path.GetDirectoryName(target);
        var directoryPrefix = Path.EndsInDirectorySeparator(_directory)
            ? _directory
            : _directory + Path.DirectorySeparatorChar;
        if (!string.Equals(parent, _directory, StringComparison.OrdinalIgnoreCase) ||
            !target.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("字体目标路径越界");
        }
        return target;
    }

    private static bool FileMatchesHash(string path, string expectedDigest)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CopyBufferSize,
                FileOptions.SequentialScan);
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[CopyBufferSize];
            long total = 0;
            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                total += read;
                if (total > DefaultMaxBytes) return false;
                sha256.AppendData(buffer, 0, read);
            }
            var actual = Convert.ToHexString(sha256.GetHashAndReset());
            return string.Equals(actual, expectedDigest, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ExtensionOf(string path) =>
        Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    internal static string SanitizeFontFileStem(string? raw)
    {
        var result = InvalidFileNameChars.Replace(raw ?? string.Empty, "_").Trim(' ', '.');
        if (result.Length > MaxStemLength)
        {
            var cut = MaxStemLength;
            if (char.IsHighSurrogate(result[cut - 1])) cut--;
            result = result[..cut].Trim(' ', '.');
        }
        if (result.Length == 0) result = "imported-font";
        if (WindowsReservedName.IsMatch(result)) result = "_" + result;
        return result;
    }

    private static bool IsSafeDirectory(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.Directory) != 0 &&
                   (attributes & FileAttributes.ReparsePoint) == 0 &&
                   (attributes & FileAttributes.Device) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSafeRegularFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                return false;
            }
            return info.LinkTarget is null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ReadBytes(FileStream stream, long fileLength, long offset, int count)
    {
        RequireRange(offset, count, fileLength);
        var buffer = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static void RequireRange(long offset, long length, long fileLength)
    {
        if (offset < 0 || length < 0 || offset > fileLength - length)
        {
            throw new InvalidDataException("字体表范围越界");
        }
    }

    private static bool TagEquals(byte[] bytes, int offset, string expected)
    {
        return bytes.Length >= offset + expected.Length &&
               bytes.AsSpan(offset, expected.Length).SequenceEqual(Encoding.Latin1.GetBytes(expected));
    }

    private sealed class NameParseBudget
    {
        public int RecordsScanned { get; set; }
        public long NameBytesRead { get; set; }
    }

    private readonly record struct NameCandidate(ushort NameId, ushort Language, ushort Platform, string Value);
}
