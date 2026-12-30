using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SubtitleFontStoreTests
{
    [Fact]
    public void ImportListsDeduplicatesAndClearsOnlyOwnedFiles()
    {
        var storeRoot = TestFiles.CreateDirectory("subtitle-fonts-");
        var sourceRoot = TestFiles.CreateDirectory("subtitle-font-source-");
        try
        {
            var store = new SubtitleFontStore(storeRoot);
            var firstSource = Path.Combine(sourceRoot, "MyFont.ttf");
            var firstBytes = BuildSfnt("Test Family", "Test Family Regular");
            File.WriteAllBytes(firstSource, firstBytes);

            var first = store.ImportFont(firstSource);
            Assert.True(File.Exists(first.Path));
            Assert.StartsWith("MyFont-", Path.GetFileName(first.Path), StringComparison.Ordinal);
            Assert.EndsWith(".ttf", first.Path, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Test Family", Assert.Single(first.Faces).Family);
            Assert.Equal("Test Family Regular", first.Faces[0].FullName);

            var second = store.ImportFont(firstSource);
            Assert.Equal(first.Path, second.Path);
            Assert.Single(Directory.GetFiles(storeRoot));
            Assert.Empty(Directory.GetFiles(storeRoot, "*.part"));

            File.WriteAllBytes(Path.Combine(storeRoot, "broken-0123456789ab.ttf"), [0x01, 0x02, 0x03, 0x04]);
            File.WriteAllBytes(Path.Combine(storeRoot, "manual.ttf"), BuildSfnt("Manual Family"));
            File.WriteAllText(Path.Combine(storeRoot, "notes.txt"), "keep me");
            File.WriteAllText(Path.Combine(storeRoot, ".font-import-orphan.part"), "orphan");
            var orphanPath = Path.Combine(storeRoot, ".font-import-orphan.part");
            File.SetLastWriteTimeUtc(orphanPath, DateTime.UtcNow.AddHours(-1));
            var freshPart = Path.Combine(storeRoot, ".font-import-fresh.part");
            File.WriteAllText(freshPart, "fresh");
            var listed = store.ListImportedFonts();
            Assert.Equal("Test Family", Assert.Single(listed).Family);
            Assert.False(File.Exists(orphanPath));
            Assert.True(File.Exists(freshPart));
            Assert.True(File.Exists(Path.Combine(storeRoot, "notes.txt")));
            Assert.True(File.Exists(Path.Combine(storeRoot, "manual.ttf")));

            var secondSource = Path.Combine(sourceRoot, "Second.otf");
            File.WriteAllBytes(secondSource, BuildSfnt("Another Family", "Another Family", scalerTag: "OTTO"));
            store.ImportFont(secondSource);
            var all = store.ListImportedFonts();
            Assert.Equal(2, all.Count);
            Assert.Equal("Another Family", all[0].Family);
            Assert.Equal("Test Family", all[1].Family);

            var clearResult = store.ClearImportedFonts();
            Assert.Equal(4, clearResult.Removed);
            Assert.False(clearResult.HasFailures);
            Assert.DoesNotContain(
                Directory.GetFiles(storeRoot, "*.ttf"),
                path => Path.GetFileName(path) != "manual.ttf");
            Assert.Empty(Directory.GetFiles(storeRoot, "*.otf"));
            Assert.Empty(Directory.GetFiles(storeRoot, "*.part"));
            Assert.True(File.Exists(Path.Combine(storeRoot, "notes.txt")));
            Assert.True(File.Exists(Path.Combine(storeRoot, "manual.ttf")));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(storeRoot);
            TestFiles.TryDeleteDirectory(sourceRoot);
        }
    }

    [Fact]
    public void ImportRejectsInvalidSourcesOversizeAndConflictingTarget()
    {
        var storeRoot = TestFiles.CreateDirectory("subtitle-fonts-invalid-");
        var sourceRoot = TestFiles.CreateDirectory("subtitle-font-source-invalid-");
        try
        {
            var store = new SubtitleFontStore(storeRoot);
            var textSource = Path.Combine(sourceRoot, "font.txt");
            File.WriteAllBytes(textSource, BuildSfnt("Bad Ext"));
            Assert.Throws<InvalidDataException>(() => store.ImportFont(textSource));

            var emptySource = Path.Combine(sourceRoot, "empty.ttf");
            File.WriteAllBytes(emptySource, []);
            Assert.Throws<InvalidDataException>(() => store.ImportFont(emptySource));

            var corruptSource = Path.Combine(sourceRoot, "corrupt.ttf");
            File.WriteAllBytes(corruptSource, [0x01, 0x02, 0x03, 0x04]);
            Assert.Throws<InvalidDataException>(() => store.ImportFont(corruptSource));

            var validSource = Path.Combine(sourceRoot, "valid.ttf");
            var validBytes = BuildSfnt("Valid Family");
            File.WriteAllBytes(validSource, validBytes);
            var tinyStore = new SubtitleFontStore(Path.Combine(storeRoot, "tiny"), maxBytes: 16);
            Assert.Throws<InvalidDataException>(() => tinyStore.ImportFont(validSource));
            Assert.False(Directory.Exists(Path.Combine(storeRoot, "tiny")) &&
                         Directory.EnumerateFiles(Path.Combine(storeRoot, "tiny")).Any());

            var digest = Convert.ToHexString(SHA256.HashData(validBytes)).ToLowerInvariant();
            var conflictName = $"valid-{digest[..12]}.ttf";
            File.WriteAllText(Path.Combine(storeRoot, conflictName), "conflicting content");
            Assert.Throws<InvalidOperationException>(() => store.ImportFont(validSource));
            Assert.Equal("conflicting content", File.ReadAllText(Path.Combine(storeRoot, conflictName)));
            Assert.Empty(Directory.GetFiles(storeRoot, ".font-import-*.part"));

            Directory.CreateDirectory(Path.Combine(storeRoot, "dir.ttf"));
            Assert.Throws<InvalidDataException>(() => store.ImportFont(Path.Combine(storeRoot, "dir.ttf")));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(storeRoot);
            TestFiles.TryDeleteDirectory(sourceRoot);
        }
    }

    [Fact]
    public void ParseFontFacesSupportsTtcTypographyFamilyAndRejectsMalformedData()
    {
        var root = TestFiles.CreateDirectory("subtitle-font-parse-");
        try
        {
            var ttcPath = Path.Combine(root, "collection.ttc");
            var ttc = BuildTtc(
                ("First Family", "First Family Regular"),
                ("Second Family", "Second Family Bold"));
            File.WriteAllBytes(ttcPath, ttc);
            var faces = SubtitleFontStore.ParseFontFaces(ttcPath);
            Assert.Equal(2, faces.Count);
            Assert.Equal("First Family", faces[0].Family);
            Assert.Equal("Second Family", faces[1].Family);

            var typographicPath = Path.Combine(root, "typo.otf");
            File.WriteAllBytes(
                typographicPath,
                BuildSfnt("Legacy Family", "Legacy Family", typographicFamily: "Typographic Family"));
            var typographicFace = Assert.Single(SubtitleFontStore.ParseFontFaces(typographicPath));
            Assert.Equal("Typographic Family", typographicFace.Family);
            Assert.Equal("Legacy Family", typographicFace.FullName);

            var longFamilyPath = Path.Combine(root, "long-family.ttf");
            File.WriteAllBytes(
                longFamilyPath,
                BuildSfnt(new string('A', SubtitleStyle.MaxFontLength + 1)));
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(longFamilyPath));

            var fallbackFamilyPath = Path.Combine(root, "long-typographic.ttf");
            File.WriteAllBytes(
                fallbackFamilyPath,
                BuildSfnt(
                    "Short Family",
                    "Short Family",
                    typographicFamily: new string('T', SubtitleStyle.MaxFontLength + 1)));
            Assert.Equal("Short Family", Assert.Single(SubtitleFontStore.ParseFontFaces(fallbackFamilyPath)).Family);

            var badOffsetPath = Path.Combine(root, "bad-offset.ttf");
            File.WriteAllBytes(badOffsetPath, BuildSfnt("Bad Offset", stringOffsetOverride: 2));
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(badOffsetPath));

            var missingNamePath = Path.Combine(root, "missing-name.ttf");
            File.WriteAllBytes(missingNamePath, BuildSfnt("No Name", includeNameTable: false));
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(missingNamePath));

            var tinyPath = Path.Combine(root, "tiny.ttf");
            File.WriteAllBytes(tinyPath, [1, 2, 3]);
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(tinyPath));

            var badScalerPath = Path.Combine(root, "bad-scaler.ttf");
            File.WriteAllBytes(badScalerPath, BuildSfnt("Bad Scaler", scalerTag: "XXXX"));
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(badScalerPath));

            var badTtcPath = Path.Combine(root, "bad.ttc");
            var badTtc = new byte[12];
            Encoding.Latin1.GetBytes("ttcf").CopyTo(badTtc, 0);
            BinaryPrimitives.WriteUInt32BigEndian(badTtc.AsSpan(8, 4), 0);
            File.WriteAllBytes(badTtcPath, badTtc);
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(badTtcPath));

            var truncatedPath = Path.Combine(root, "truncated.ttf");
            var valid = BuildSfnt("Truncated Family");
            File.WriteAllBytes(truncatedPath, valid[..^3]);
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(truncatedPath));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void ClearImportedFontsReportsPartialFailuresAndKeepsManualFiles()
    {
        var root = TestFiles.CreateDirectory("subtitle-fonts-clear-");
        try
        {
            var one = Path.Combine(root, "one-0123456789ab.ttf");
            var two = Path.Combine(root, "two-abcdef123456.ttf");
            var manual = Path.Combine(root, "manual.ttf");
            File.WriteAllBytes(one, BuildSfnt("One Family"));
            File.WriteAllBytes(two, BuildSfnt("Two Family"));
            File.WriteAllBytes(manual, BuildSfnt("Manual Family"));
            var store = new SubtitleFontStore(root);
            using (var locked = new FileStream(one, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var first = store.ClearImportedFonts();
                Assert.Equal(1, first.Removed);
                Assert.Equal(Path.GetFileName(one), Assert.Single(first.FailedFileNames));
                Assert.True(first.HasFailures);
                Assert.True(File.Exists(one));
                Assert.False(File.Exists(two));
                Assert.True(File.Exists(manual));
            }
            var second = store.ClearImportedFonts();
            Assert.Equal(1, second.Removed);
            Assert.False(second.HasFailures);
            Assert.False(File.Exists(one));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public async Task ConcurrentStoreInstancesSerializeImportAndList()
    {
        var storeRoot = TestFiles.CreateDirectory("subtitle-fonts-concurrent-");
        var sourceRoot = TestFiles.CreateDirectory("subtitle-font-source-concurrent-");
        try
        {
            var firstSource = Path.Combine(sourceRoot, "First.ttf");
            var secondSource = Path.Combine(sourceRoot, "Second.ttf");
            File.WriteAllBytes(firstSource, BuildSfnt("First Concurrent"));
            File.WriteAllBytes(secondSource, BuildSfnt("Second Concurrent"));
            var firstStore = new SubtitleFontStore(storeRoot);
            var secondStore = new SubtitleFontStore(storeRoot);
            Task[] tasks =
            [
                Task.Run(() => { firstStore.ImportFont(firstSource); }),
                Task.Run(() => { secondStore.ListImportedFonts(); }),
                Task.Run(() => { secondStore.ImportFont(secondSource); }),
                Task.Run(() => { firstStore.ImportFont(firstSource); }),
            ];
            await Task.WhenAll(tasks);
            var listed = new SubtitleFontStore(storeRoot).ListImportedFonts();
            Assert.Equal(2, listed.Count);
            Assert.Empty(Directory.GetFiles(storeRoot, ".font-import-*.part"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(storeRoot);
            TestFiles.TryDeleteDirectory(sourceRoot);
        }
    }

    [Fact]
    public void ResolveMpvDirectoryRequiresInitializedDataRoot()
    {
        var options = AppPaths.Options;
        var dataRoot = AppPaths.DataRoot;
        var isPortable = AppPaths.IsPortable;
        var root = TestFiles.CreateDirectory("subtitle-fonts-root-");
        try
        {
            var settings = new SubtitleSettings { UseImportedFonts = true };
            AppPaths.RestoreState(new LaunchOptions(), string.Empty, false);
            Assert.Equal(string.Empty, SubtitleFontStore.ResolveMpvDirectory(settings));
            AppPaths.RestoreState(new LaunchOptions(), root, false);
            Assert.Equal(Path.Combine(root, "fonts"), SubtitleFontStore.ResolveMpvDirectory(settings));
            settings.UseImportedFonts = false;
            Assert.Equal(string.Empty, SubtitleFontStore.ResolveMpvDirectory(settings));
        }
        finally
        {
            AppPaths.RestoreState(options, dataRoot, isPortable);
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void DecodeNameSupportsPlatformEncodingsAndRejectsControls()
    {
        Assert.Equal("é", SubtitleFontStore.DecodeName(1, 0, [0x8E]));
        Assert.Equal("A", SubtitleFontStore.DecodeName(2, 0, [0x41]));
        Assert.Equal("字", SubtitleFontStore.DecodeName(
            3,
            10,
            [0x00, 0x00, 0x5B, 0x57]));
        Assert.Equal("Z", SubtitleFontStore.DecodeName(0, 0, [0x00, 0x5A]));
        Assert.Null(SubtitleFontStore.DecodeName(3, 1, [0x00, 0x41, 0x00, 0x01]));
    }

    [Fact]
    public void ParseFontFacesRejectsExcessiveNameRecordsAcrossTtcFaces()
    {
        var root = TestFiles.CreateDirectory("subtitle-font-budget-");
        try
        {
            var records = Enumerable.Range(0, 4096)
                .Select(_ => ((ushort)3, (ushort)1, (ushort)0x0409, (ushort)1, "A"))
                .ToList();
            const int faceCount = 5;
            var headerLength = 12 + faceCount * 4;
            var face = BuildSfntCore(records, "OTTO", headerLength, includeNameTable: true);
            var ttc = new byte[headerLength + face.Length];
            Encoding.Latin1.GetBytes("ttcf").CopyTo(ttc, 0);
            BinaryPrimitives.WriteUInt32BigEndian(ttc.AsSpan(4, 4), 0x00010000);
            BinaryPrimitives.WriteUInt32BigEndian(ttc.AsSpan(8, 4), faceCount);
            for (var i = 0; i < faceCount; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(ttc.AsSpan(12 + i * 4, 4), (uint)headerLength);
            }
            face.CopyTo(ttc, headerLength);
            var path = Path.Combine(root, "too-many.ttc");
            File.WriteAllBytes(path, ttc);
            Assert.Throws<InvalidDataException>(() => SubtitleFontStore.ParseFontFaces(path));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SanitizeFontFileStemHandlesReservedNamesAndSurrogateBoundary()
    {
        Assert.Equal("_CON", SubtitleFontStore.SanitizeFontFileStem("CON"));
        Assert.Equal("_CON.foo", SubtitleFontStore.SanitizeFontFileStem("CON.foo"));
        Assert.Equal("_NUL.1", SubtitleFontStore.SanitizeFontFileStem("NUL.1"));
        Assert.Equal("_COM¹", SubtitleFontStore.SanitizeFontFileStem("COM¹"));
        Assert.Equal("_CONIN$", SubtitleFontStore.SanitizeFontFileStem("CONIN$"));
        Assert.Equal("_lpt1", SubtitleFontStore.SanitizeFontFileStem("lpt1"));
        Assert.Equal("a_b__c_", SubtitleFontStore.SanitizeFontFileStem("a<b>:c?"));
        Assert.Equal("imported-font", SubtitleFontStore.SanitizeFontFileStem("  ...  "));
        var overflow = new string('a', 79) + char.ConvertFromUtf32(0x1F600) + "b";
        var sanitized = SubtitleFontStore.SanitizeFontFileStem(overflow);
        Assert.Equal(79, sanitized.Length);
        Assert.DoesNotContain(sanitized, char.IsSurrogate);
    }

    [Fact]
    public void ParseFontFacesReadsInstalledWindowsFonts()
    {
        var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (string.IsNullOrEmpty(fontsDir) || !Directory.Exists(fontsDir)) return;
        var files = Directory.EnumerateFiles(fontsDir)
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".ttf" or ".otf" or ".ttc")
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
        if (files.Count == 0) return;
        foreach (var file in files)
        {
            var faces = SubtitleFontStore.ParseFontFaces(file);
            Assert.NotEmpty(faces);
            Assert.All(faces, face =>
            {
                Assert.False(string.IsNullOrWhiteSpace(face.Family));
                Assert.False(string.IsNullOrWhiteSpace(face.FullName));
            });
        }
    }

    [Fact]
    public void SystemFontFamiliesAreTrimmedDistinctAndHaveNoVerticalAliases()
    {
        var names = SubtitleSystemFonts.EnumerateSystemFontFamilies();
        Assert.NotEmpty(names);
        Assert.All(names, name =>
        {
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.Equal(name.Trim(), name);
            Assert.False(name.StartsWith('@'));
        });
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    private static byte[] BuildSfnt(
        string family,
        string? fullName = null,
        string scalerTag = "OTTO",
        string? typographicFamily = null,
        bool includeNameTable = true,
        ushort? stringOffsetOverride = null)
    {
        var records = new List<(ushort Platform, ushort Encoding, ushort Language, ushort NameId, string Value)>();
        if (typographicFamily is not null)
        {
            records.Add((3, 1, 0x0409, 16, typographicFamily));
        }
        if (family.Length > 0)
        {
            records.Add((3, 1, 0x0409, 1, family));
        }
        records.Add((3, 1, 0x0409, 4, fullName ?? family));
        return BuildSfntCore(records, scalerTag, 0, includeNameTable, stringOffsetOverride);
    }

    private static byte[] BuildTtc(params (string Family, string FullName)[] faces)
    {
        var headerLength = 12 + faces.Length * 4;
        var offsets = new int[faces.Length];
        var faceBytes = new byte[faces.Length][];
        var offset = headerLength;
        for (var i = 0; i < faces.Length; i++)
        {
            offsets[i] = offset;
            faceBytes[i] = BuildSfntCore(
                [
                    (3, 1, 0x0409, 1, faces[i].Family),
                    (3, 1, 0x0409, 4, faces[i].FullName),
                ],
                "OTTO",
                offset,
                includeNameTable: true);
            offset += faceBytes[i].Length;
        }
        var result = new byte[offset];
        Encoding.Latin1.GetBytes("ttcf").CopyTo(result, 0);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4, 4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8, 4), (uint)faces.Length);
        for (var i = 0; i < faces.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(12 + i * 4, 4), (uint)offsets[i]);
            faceBytes[i].CopyTo(result, offsets[i]);
        }
        return result;
    }

    private static byte[] BuildSfntCore(
        IReadOnlyList<(ushort Platform, ushort Encoding, ushort Language, ushort NameId, string Value)> records,
        string scalerTag,
        int faceOffset,
        bool includeNameTable,
        ushort? stringOffsetOverride = null)
    {
        var encoded = records.Select(record => Encoding.BigEndianUnicode.GetBytes(record.Value)).ToList();
        var storageLength = encoded.Sum(bytes => bytes.Length);
        var nameTable = new byte[6 + records.Count * 12 + storageLength];
        BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(2, 2), (ushort)records.Count);
        BinaryPrimitives.WriteUInt16BigEndian(
            nameTable.AsSpan(4, 2),
            stringOffsetOverride ?? (ushort)(6 + records.Count * 12));
        var storageOffset = 6 + records.Count * 12;
        var relativeOffset = 0;
        for (var i = 0; i < records.Count; i++)
        {
            var recordOffset = 6 + i * 12;
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(recordOffset, 2), records[i].Platform);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(recordOffset + 2, 2), records[i].Encoding);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(recordOffset + 4, 2), records[i].Language);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(recordOffset + 6, 2), records[i].NameId);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(recordOffset + 8, 2), (ushort)encoded[i].Length);
            BinaryPrimitives.WriteUInt16BigEndian(nameTable.AsSpan(recordOffset + 10, 2), (ushort)relativeOffset);
            encoded[i].CopyTo(nameTable, storageOffset + relativeOffset);
            relativeOffset += encoded[i].Length;
        }

        var tableData = includeNameTable ? nameTable : [];
        var result = new byte[28 + tableData.Length];
        Encoding.Latin1.GetBytes(scalerTag).CopyTo(result, 0);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4, 2), 1);
        Encoding.Latin1.GetBytes(includeNameTable ? "name" : "cmap").CopyTo(result, 12);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(20, 4), (uint)(faceOffset + 28));
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(24, 4), (uint)tableData.Length);
        tableData.CopyTo(result, 28);
        return result;
    }
}
