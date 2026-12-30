using System.Text.Json;
using UnUPlayer.App.Player;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlaybackInteractionTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"playback":{"seekStepSeconds":-1,"holdSpeedPercent":0}}""")]
    [InlineData("""{"playback":{"seekStepSeconds":7,"holdSpeedPercent":321}}""")]
    [InlineData("""{"playback":{"seekStepSeconds":[],"holdSpeedPercent":"bad"}}""")]
    public void MissingOrInvalidKeyboardSettingsRetainOriginalBehavior(string json)
    {
        var settings = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)!;
        settings.Normalize();
        Assert.Equal(5, settings.Playback.SeekStepSeconds);
        Assert.Equal(200, settings.Playback.HoldSpeedPercent);
    }

    [Fact]
    public void SupportedKeyboardPresetsSurviveSettingsRoundTrip()
    {
        var context = SettingsJsonContext.Default.AppSettings;
        var settings = new AppSettings();
        settings.Playback.EndBehavior = PlaybackEndBehaviors.Pause;
        foreach (var step in new[] { 3, 5, 10, 15, 30, 60 })
        foreach (var percent in new[] { 150, 200, 250, 300, 350, 400 })
        {
            settings.Playback.SeekStepSeconds = step;
            settings.Playback.HoldSpeedPercent = percent;
            var copy = JsonSerializer.Deserialize(JsonSerializer.Serialize(settings, context), context)!;
            copy.Normalize();
            Assert.Equal(step, copy.Playback.SeekStepSeconds);
            Assert.Equal(percent, copy.Playback.HoldSpeedPercent);
            Assert.Equal(PlaybackEndBehaviors.Pause, copy.Playback.EndBehavior);
        }
    }

    [Fact]
    public void SubtitlePreviewOnlyOverridesEditedFieldsUntilReset()
    {
        var original = SubtitleStyle.FromSettings(new SubtitleSettings { Scale = 1, Bold = true });
        var edits = new PlaybackSubtitleEdits();
        Assert.Equal(original, edits.Resolve(1, original));
        edits.Scale = 1.5;
        edits.Bold = false;
        var updated = original with { Font = "宋体", BorderSize = 3, Color = "#FFAABBCC" };
        var resolved = edits.Resolve(1, updated);
        Assert.Equal(updated with { Scale = 1.5, Bold = false }, resolved);
        Assert.Equal(1, updated.Scale);
        Assert.True(updated.Bold);
        Assert.True(edits.HasChanges);
        edits.Clear();
        Assert.False(edits.HasChanges);
        Assert.Equal(updated, edits.Resolve(1, updated));
    }

    [Fact]
    public void LoadingAnotherEpisodeOrReplayingResetsAllTemporarySubtitleStyles()
    {
        var defaults = SubtitleStyle.FromSettings(new SubtitleSettings { Scale = 1, BorderSize = 2, Bold = false });
        var edits = new PlaybackSubtitleEdits();
        edits.Resolve(10, defaults);
        edits.Scale = 10;
        edits.BorderSize = -1;
        edits.Bold = true;
        Assert.Equal(defaults with { Scale = 4, BorderSize = 0, Bold = true }, edits.Resolve(10, defaults));
        Assert.Equal(defaults, edits.Resolve(11, defaults));
        Assert.False(edits.HasChanges);
        edits.BorderSize = 4;
        Assert.Equal(4, edits.Resolve(11, defaults).BorderSize);
        Assert.Equal(defaults, edits.Resolve(12, defaults));
    }
}
