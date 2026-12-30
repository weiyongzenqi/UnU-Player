using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class ThemeSchemeTests
{
    [Fact]
    public void ExportImportRoundTripsNamedPreset()
    {
        var theme = ThemePresets.Find("sakura").ToSettings();
        var json = ThemeScheme.ExportJson(theme);
        Assert.True(ThemeScheme.TryImportJson(json, new ThemeSettings(), out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal("sakura", parsed!.PresetId);
        Assert.Equal(theme.Accent, parsed.Accent);
        Assert.Equal(theme.Background, parsed.Background);
        Assert.Equal(theme.Glass, parsed.Glass);
        Assert.Equal(theme.Radius, parsed.Radius, 3);
        Assert.Equal(theme.Nav, parsed.Nav);
        Assert.Equal(theme.Font, parsed.Font);
        Assert.Equal(theme.Motion, parsed.Motion);
        Assert.Equal(theme.Player, parsed.Player);
    }

    [Fact]
    public void ExportImportRoundTripsCustomTheme()
    {
        var theme = ThemePresets.Find("starry").ToSettings();
        theme.PresetId = "custom";
        theme.Mode = "light";
        theme.Background = "#F0F4FA";
        theme.Accent = "#123456";
        theme.Accent2 = "#ABCDEF";
        theme.Nav = "top";
        theme.Font = "editorial";
        theme.Motion = "expressive";
        theme.Player = "minimal";
        theme.Radius = 7;
        var json = ThemeScheme.ExportJson(theme);
        Assert.True(ThemeScheme.TryImportJson(json, new ThemeSettings(), out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal("custom", parsed!.PresetId);
        Assert.Equal("light", parsed.Mode);
        Assert.Equal("#F0F4FA", parsed.Background);
        Assert.Equal("#123456", parsed.Accent);
        Assert.Equal("top", parsed.Nav);
        Assert.Equal("editorial", parsed.Font);
        Assert.Equal("expressive", parsed.Motion);
        Assert.Equal("minimal", parsed.Player);
        Assert.Equal(7, parsed.Radius);
    }

    [Fact]
    public void ImportAcceptsPickerTokensSchema()
    {
        const string json = """
        {
          "app": "UnU-Player for Windows",
          "kind": "ui-style-scheme",
          "version": 1,
          "preset": "青柠脉冲",
          "basePreset": "lime",
          "tokens": {
            "mode": "dark", "accent": "#9BE15D", "accent2": "#38BDF8", "bg": "#0D1110",
            "material": "solid", "glass": 35, "radius": 8, "density": "compact",
            "nav": "top", "font": "modern", "card": "outline", "motion": "standard", "player": "minimal"
          }
        }
        """;
        Assert.True(ThemeScheme.TryImportJson(json, new ThemeSettings(), out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal("lime", parsed!.PresetId);
        Assert.Equal("outline", parsed.Card);
    }

    [Fact]
    public void ImportRejectsInvalidJsonAndInvalidValues()
    {
        Assert.False(ThemeScheme.TryImportJson("{", new ThemeSettings(), out _, out var syntaxError));
        Assert.Contains("JSON", syntaxError);

        const string badMode = """{"tokens":{"mode":"neon"}}""";
        Assert.False(ThemeScheme.TryImportJson(badMode, new ThemeSettings(), out _, out var modeError));
        Assert.Contains("mode", modeError);

        const string badColor = """{"tokens":{"accent":"#12"}}""";
        Assert.False(ThemeScheme.TryImportJson(badColor, new ThemeSettings(), out _, out var colorError));
        Assert.Contains("accent", colorError);

        Assert.False(ThemeScheme.TryImportJson("{}", new ThemeSettings(), out _, out var emptyError));
        Assert.Contains("未找到", emptyError);
    }

    [Theory]
    [InlineData("""{"tokens":{"glass":"60"}}""", "glass")]
    [InlineData("""{"tokens":{"accent":123}}""", "accent")]
    [InlineData("""{"tokens":{"radius":null}}""", "radius")]
    [InlineData("""{"tokens":[]}""", "tokens")]
    public void ImportRejectsWrongFieldTypes(string json, string expectedField)
    {
        Assert.False(ThemeScheme.TryImportJson(json, new ThemeSettings(), out var parsed, out var error));
        Assert.Null(parsed);
        Assert.Contains(expectedField, error);
    }

    [Fact]
    public void ImportKeepsFallbackForMissingFieldsAndClampsRanges()
    {
        var fallback = ThemePresets.Find("inkgold").ToSettings();
        const string json = """{"tokens":{"glass":150,"radius":99}}""";
        Assert.True(ThemeScheme.TryImportJson(json, fallback, out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal(100, parsed!.Glass);
        Assert.Equal(24, parsed.Radius);
        Assert.Equal(fallback.Accent, parsed.Accent);
        Assert.Equal(fallback.Card, parsed.Card);
        Assert.Equal("custom", parsed.PresetId);
    }
}
