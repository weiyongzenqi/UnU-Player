using System.Globalization;
using System.IO;
using System.Text.Json;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SubtitleStyleTests
{
    [Fact]
    public void DefaultsAndInvalidValuesNormalizeToSafeDefaults()
    {
        var defaults = new SubtitleSettings();
        defaults.Normalize();
        Assert.Equal(string.Empty, defaults.Font);
        Assert.False(defaults.UseImportedFonts);
        Assert.Equal(1.0, defaults.Scale);
        Assert.Equal("#FFFFFFFF", defaults.Color);
        Assert.Equal(2.0, defaults.BorderSize);
        Assert.False(defaults.Bold);
        Assert.Equal("force", defaults.StyleOverride);

        var invalid = new SubtitleSettings
        {
            Font = null!,
            Scale = double.NaN,
            Color = "red",
            BorderSize = double.PositiveInfinity,
            StyleOverride = "bad",
        };
        invalid.Normalize();
        Assert.Equal(string.Empty, invalid.Font);
        Assert.Equal(1.0, invalid.Scale);
        Assert.Equal("#FFFFFFFF", invalid.Color);
        Assert.Equal(2.0, invalid.BorderSize);
        Assert.Equal("force", invalid.StyleOverride);
    }

    [Fact]
    public void FontScaleColorBorderAndOverrideClampNormalizeDeterministically()
    {
        var settings = new SubtitleSettings
        {
            Font = "  Microsoft YaHei\u0007 \r\n",
            Scale = 9.0,
            Color = "#80a1b2c3",
            BorderSize = -2.0,
            Bold = true,
            StyleOverride = " SCALE ",
        };
        settings.Normalize();
        Assert.Equal("Microsoft YaHei", settings.Font);
        Assert.Equal(4.0, settings.Scale);
        Assert.Equal("#80A1B2C3", settings.Color);
        Assert.Equal(0.0, settings.BorderSize);
        Assert.True(settings.Bold);
        Assert.Equal("scale", settings.StyleOverride);

        Assert.Equal(0.5, SubtitleStyle.NormalizeScale(0.1));
        Assert.Equal(1.3, SubtitleStyle.NormalizeScale(1.26));
        Assert.Equal(6.0, SubtitleStyle.NormalizeBorderSize(9.9));
        Assert.Equal(2.3, SubtitleStyle.NormalizeBorderSize(2.25));
        Assert.Equal("#FFAABBCC", SubtitleStyle.NormalizeColor("#aabbcc"));
        Assert.Equal("#FFFFFFFF", SubtitleStyle.NormalizeColor("#gggggg"));
        Assert.Equal("yes", SubtitleStyle.NormalizeStyleOverride("YES"));

        var longFont = new string('f', SubtitleStyle.MaxFontLength + 20);
        Assert.Equal(SubtitleStyle.MaxFontLength, SubtitleStyle.NormalizeFont(longFont).Length);

        var emoji = char.ConvertFromUtf32(0x1F600);
        var directory = $" D:\\Fonts\\字幕\u0007{emoji} ";
        Assert.Equal($"D:\\Fonts\\字幕{emoji}", SubtitleStyle.NormalizeFontsDirectory(directory));
        Assert.Equal(string.Empty, SubtitleStyle.NormalizeFontsDirectory(" \t\r\n"));
        var longDirectory = new string('d', SubtitleStyle.MaxFontsDirectoryLength + 20);
        Assert.Equal(SubtitleStyle.MaxFontsDirectoryLength, SubtitleStyle.NormalizeFontsDirectory(longDirectory).Length);
        Assert.True(SubtitleStyle.ShouldRestoreDefaultFontsDirectory(string.Empty, customDirectoryApplied: true));
        Assert.False(SubtitleStyle.ShouldRestoreDefaultFontsDirectory("D:\\Fonts", customDirectoryApplied: true));
        Assert.False(SubtitleStyle.ShouldRestoreDefaultFontsDirectory(string.Empty, customDirectoryApplied: false));
        Assert.True(SubtitleStyle.NextFontsDirectoryAppliedAfterSet(previousApplied: false, setSucceeded: true));
        Assert.False(SubtitleStyle.NextFontsDirectoryAppliedAfterSet(previousApplied: false, setSucceeded: false));
        Assert.True(SubtitleStyle.NextFontsDirectoryAppliedAfterSet(previousApplied: true, setSucceeded: false));
        Assert.True(SubtitleStyle.NextFontsDirectoryAppliedAfterRestore(previousApplied: true, restoreSucceeded: false));
        Assert.False(SubtitleStyle.NextFontsDirectoryAppliedAfterRestore(previousApplied: true, restoreSucceeded: true));
    }

    [Fact]
    public void NormalizeFontKeepsNonBmpRunesIntactWithinLengthBudget()
    {
        var emoji = char.ConvertFromUtf32(0x1F600);
        var exact = new string('a', 126) + emoji + "z";
        var exactResult = SubtitleStyle.NormalizeFont(exact);
        Assert.Equal(SubtitleStyle.MaxFontLength, exactResult.Length);
        Assert.Equal(emoji, exactResult[^2..]);

        var overflow = new string('a', 127) + emoji + "b";
        var overflowResult = SubtitleStyle.NormalizeFont(overflow);
        Assert.Equal(127, overflowResult.Length);
        Assert.DoesNotContain(overflowResult, char.IsSurrogate);

        var isolated = new string('a', 127) + "\uD83D" + "b";
        var isolatedResult = SubtitleStyle.NormalizeFont(isolated);
        Assert.Equal(SubtitleStyle.MaxFontLength, isolatedResult.Length);
        Assert.DoesNotContain(isolatedResult, char.IsSurrogate);
        Assert.Equal("b", isolatedResult[^1..]);
    }

    [Fact]
    public void FontAppliedStateOnlyChangesOnSuccessfulMpvWrites()
    {
        Assert.False(SubtitleStyle.ShouldRestoreDefaultFont("", customFontApplied: false));
        Assert.True(SubtitleStyle.ShouldRestoreDefaultFont("   ", customFontApplied: true));
        Assert.False(SubtitleStyle.ShouldRestoreDefaultFont("Microsoft YaHei", customFontApplied: true));

        Assert.False(SubtitleStyle.NextFontAppliedAfterCustomSet(previousFontApplied: false, customFontSetSucceeded: false));
        Assert.True(SubtitleStyle.NextFontAppliedAfterCustomSet(previousFontApplied: false, customFontSetSucceeded: true));
        Assert.True(SubtitleStyle.NextFontAppliedAfterCustomSet(previousFontApplied: true, customFontSetSucceeded: false));
        Assert.True(SubtitleStyle.NextFontAppliedAfterCustomSet(previousFontApplied: true, customFontSetSucceeded: true));

        Assert.True(SubtitleStyle.NextFontAppliedAfterRestore(previousFontApplied: true, restoreSucceeded: false));
        Assert.False(SubtitleStyle.NextFontAppliedAfterRestore(previousFontApplied: true, restoreSucceeded: true));
        Assert.False(SubtitleStyle.NextFontAppliedAfterRestore(previousFontApplied: false, restoreSucceeded: false));
        Assert.False(SubtitleStyle.NextFontAppliedAfterRestore(previousFontApplied: false, restoreSucceeded: true));
    }

    [Fact]
    public void SettingsStoreLoadsLegacyAndInvalidSubtitleStyleFields()
    {
        var root = TestFiles.CreateDirectory("subtitle-settings-");
        try
        {
            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"subtitle":{"autoLoadSibling":false,"languagePreference":"tc"}}""");
            SettingsStore.LoadFrom(root);
            var legacy = SettingsStore.Current.Subtitle;
            Assert.False(legacy.AutoLoadSibling);
            Assert.Equal("tc", legacy.LanguagePreference);
            Assert.Equal(string.Empty, legacy.Font);
            Assert.False(legacy.UseImportedFonts);
            Assert.Equal(1.0, legacy.Scale);
            Assert.Equal("#FFFFFFFF", legacy.Color);
            Assert.Equal(2.0, legacy.BorderSize);
            Assert.False(legacy.Bold);
            Assert.Equal("force", legacy.StyleOverride);

            File.WriteAllText(
                Path.Combine(root, "settings.json"),
                """{"version":1,"subtitle":{"font":null,"scale":9,"color":"invalid","borderSize":-3,"bold":true,"styleOverride":"BOGUS"}}""");
            SettingsStore.LoadFrom(root);
            var invalid = SettingsStore.Current.Subtitle;
            Assert.Equal(string.Empty, invalid.Font);
            Assert.Equal(4.0, invalid.Scale);
            Assert.Equal("#FFFFFFFF", invalid.Color);
            Assert.Equal(0.0, invalid.BorderSize);
            Assert.True(invalid.Bold);
            Assert.Equal("force", invalid.StyleOverride);

            invalid.Scale = 1.5;
            invalid.Color = "#FF112233";
            SettingsStore.RequestSave();
            SettingsStore.SaveNow();
            SettingsStore.LoadFrom(root);
            Assert.Equal(1.5, SettingsStore.Current.Subtitle.Scale);
            Assert.Equal("#FF112233", SettingsStore.Current.Subtitle.Color);
            Assert.True(SettingsStore.Current.Subtitle.Bold);
        }
        finally
        {
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SubtitleStylePreviewNotificationSkipsFullSettingsBroadcast()
    {
        var root = TestFiles.CreateDirectory("subtitle-preview-");
        var previewCount = 0;
        var settingsCount = 0;
        Action onPreview = () => previewCount++;
        Action onSettings = () => settingsCount++;
        try
        {
            SettingsStore.LoadFrom(root);
            SettingsStore.SubtitleStyleChanged += onPreview;
            SettingsStore.SettingsChanged += onSettings;
            SettingsStore.Current.Subtitle.Scale = 1.8;
            SettingsStore.NotifySubtitleStyleChanged();
            Assert.Equal(1, previewCount);
            Assert.Equal(0, settingsCount);
        }
        finally
        {
            SettingsStore.SubtitleStyleChanged -= onPreview;
            SettingsStore.SettingsChanged -= onSettings;
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void BuildsMpvRuntimePropertiesFromSnapshot()
    {
        var defaults = SubtitleStyle.BuildMpvProperties(
            SubtitleStyle.FromSettings(new SubtitleSettings()));
        var defaultMap = defaults.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.DoesNotContain("sub-font", defaultMap.Keys);
        Assert.DoesNotContain("sub-fonts-dir", defaultMap.Keys);
        Assert.Equal("force", defaultMap["sub-ass-override"]);
        Assert.Equal("1.0", defaultMap["sub-scale"]);
        Assert.Equal("#FFFFFFFF", defaultMap["sub-color"]);
        Assert.Equal("2.0", defaultMap["sub-border-size"]);
        Assert.Equal("no", defaultMap["sub-bold"]);

        var snapshot = SubtitleStyle.FromSettings(new SubtitleSettings
        {
            Font = " Microsoft YaHei ",
            UseImportedFonts = true,
            Scale = 1.26,
            Color = "#ffffff00",
            BorderSize = 3.5,
            Bold = true,
            StyleOverride = "scale",
        }, " D:\\Data\\fonts ");
        Assert.Equal("Microsoft YaHei", snapshot.Font);
        Assert.Equal("D:\\Data\\fonts", snapshot.FontsDirectory);
        Assert.Equal(1.3, snapshot.Scale);
        Assert.Equal("#FFFFFF00", snapshot.Color);
        Assert.Equal(
            "1.3",
            snapshot.Scale.ToString("0.0#", CultureInfo.InvariantCulture));
        var properties = SubtitleStyle.BuildMpvProperties(snapshot)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("Microsoft YaHei", properties["sub-font"]);
        Assert.Equal("D:\\Data\\fonts", properties["sub-fonts-dir"]);
        Assert.Equal("scale", properties["sub-ass-override"]);
        Assert.Equal("1.3", properties["sub-scale"]);
        Assert.Equal("#FFFFFF00", properties["sub-color"]);
        Assert.Equal("3.5", properties["sub-border-size"]);
        Assert.Equal("yes", properties["sub-bold"]);
    }

    [Fact]
    public void SubtitleStylePreviewNotificationIsolatesThrowingSubscribers()
    {
        var root = TestFiles.CreateDirectory("subtitle-preview-errors-");
        var goodCount = 0;
        Action throwing = () => throw new InvalidOperationException("boom");
        Action good = () => goodCount++;
        try
        {
            SettingsStore.LoadFrom(root);
            SettingsStore.SubtitleStyleChanged += throwing;
            SettingsStore.SubtitleStyleChanged += good;
            SettingsStore.NotifySubtitleStyleChanged();
            Assert.Equal(1, goodCount);
        }
        finally
        {
            SettingsStore.SubtitleStyleChanged -= throwing;
            SettingsStore.SubtitleStyleChanged -= good;
            SettingsStore.ResetForTests();
            TestFiles.TryDeleteDirectory(root);
        }
    }

    [Fact]
    public void SubtitleStyleSettingsRoundTripThroughJson()
    {
        var settings = new AppSettings
        {
            Subtitle = new SubtitleSettings
            {
                Font = "Microsoft YaHei",
                UseImportedFonts = true,
                Scale = 1.5,
                Color = "#FFFFFF00",
                BorderSize = 3.5,
                Bold = true,
                StyleOverride = "scale",
            },
        };
        var json = JsonSerializer.Serialize(settings, SettingsJsonContext.Default.AppSettings);
        var restored = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings);
        Assert.NotNull(restored);
        Assert.Equal("Microsoft YaHei", restored!.Subtitle.Font);
        Assert.True(restored.Subtitle.UseImportedFonts);
        Assert.Equal(1.5, restored.Subtitle.Scale);
        Assert.Equal("#FFFFFF00", restored.Subtitle.Color);
        Assert.Equal(3.5, restored.Subtitle.BorderSize);
        Assert.True(restored.Subtitle.Bold);
        Assert.Equal("scale", restored.Subtitle.StyleOverride);
    }
}
