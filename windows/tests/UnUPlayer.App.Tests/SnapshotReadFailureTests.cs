using System.Text;
using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SnapshotReadFailureTests : IDisposable
{
    private readonly string _root = TestFiles.CreateDirectory("snapshot-read-");
    private string SettingsPath => Path.Combine(_root, "settings.json");
    private string HistoryPath => Path.Combine(_root, "playback-history.json");
    private const string ValidSettings = """{"version":1,"theme":{"nav":"top"}}""";
    private const string ValidHistory =
        """{"version":1,"entries":[{"path":"D:/old.mp4","title":"旧记录","position":71}]}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedFileSurvivesExitAndOnlyItsStoreBlocksSaving(bool lockSettings)
    {
        File.WriteAllText(SettingsPath, ValidSettings);
        File.WriteAllText(HistoryPath, ValidHistory);
        var protectedPath = lockSettings ? SettingsPath : HistoryPath;
        var original = File.ReadAllBytes(protectedPath);
        using (File.Open(protectedPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            LoadBoth();
        }
        Assert.Equal(lockSettings, SettingsStore.IsSaveBlocked);
        Assert.Equal(!lockSettings, PlaybackHistoryStore.IsSaveBlocked);
        // 读取时被锁，退出前已解锁。退出快照不能把正常文件清空。
        await FlushBothAsync();
        Assert.Equal(original, File.ReadAllBytes(protectedPath));
        SettingsStore.Current.DisclaimerAccepted = true;
        SettingsStore.RequestSave();
        PlaybackHistoryStore.Record("D:/new.mp4", 43, 120);
        await FlushBothAsync();
        Assert.Equal(original, File.ReadAllBytes(protectedPath));

        LoadBoth();
        Assert.False(SettingsStore.IsSaveBlocked);
        Assert.False(PlaybackHistoryStore.IsSaveBlocked);
        Assert.Equal("top", SettingsStore.Current.Theme.Nav);
        Assert.Equal(71, PlaybackHistoryStore.Find("D:/old.mp4")!.Position);
        Assert.Equal(!lockSettings, SettingsStore.Current.DisclaimerAccepted);
        Assert.Equal(lockSettings, PlaybackHistoryStore.Find("D:/new.mp4") is not null);

        SettingsStore.Current.Theme.Nav = "sidebar";
        PlaybackHistoryStore.Record("D:/old.mp4", 91, 120);
        await FlushBothAsync();
        LoadBoth();
        Assert.Equal("sidebar", SettingsStore.Current.Theme.Nav);
        Assert.Equal(91, PlaybackHistoryStore.Find("D:/old.mp4")!.Position);
    }

    [Theory]
    [InlineData("{", "[")]
    [InlineData("null", "null")]
    [InlineData("[]", """{"entries":null}""")]
    [InlineData("""{"version":2}""", """{"version":2,"entries":[]}""")]
    [InlineData("""{"theme":false}""", """{"unrecognized":true}""")]
    public async Task InvalidFilesRemainUntouchedAcrossAllSavePaths(string settings, string history)
    {
        File.WriteAllText(SettingsPath, settings);
        File.WriteAllText(HistoryPath, history);
        LoadBoth();
        Assert.True(SettingsStore.IsSaveBlocked);
        Assert.True(PlaybackHistoryStore.IsSaveBlocked);
        Assert.Empty(PlaybackHistoryStore.Snapshot());
        var notifications = 0;
        void OnChange() => notifications++;
        SettingsStore.SettingsChanged += OnChange;
        try
        {
            SettingsStore.Current.Theme.Nav = "top";
            SettingsStore.RequestSave();
        }
        finally
        {
            SettingsStore.SettingsChanged -= OnChange;
        }
        Assert.Equal(1, notifications);
        Assert.Equal("top", SettingsStore.Current.Theme.Nav);
        PlaybackHistoryStore.Record("D:/temporary.mp4", 21, 120);
        Assert.Equal(21, Assert.Single(PlaybackHistoryStore.Snapshot()).Position);
        SettingsStore.SaveNow();
        PlaybackHistoryStore.SaveNow();
        await FlushBothAsync();
        Assert.True(PlaybackHistoryStore.HasUnsavedChanges);
        Assert.Equal(settings, File.ReadAllText(SettingsPath));
        Assert.Equal(history, File.ReadAllText(HistoryPath));
        Assert.False(File.Exists(SettingsPath + ".tmp"));
        Assert.False(File.Exists(HistoryPath + ".part"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidUtf8InStringBlocksSaveWithOrWithoutPreamble(bool withPreamble)
    {
        byte[] Corrupt(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            bytes[Array.IndexOf(bytes, (byte)'~')] = 0xff;
            return withPreamble ? [.. Encoding.UTF8.Preamble, .. bytes] : bytes;
        }
        var settings = Corrupt(ValidSettings.Replace("top", "t~p"));
        var history = Corrupt(ValidHistory.Replace("旧记录", "~记录"));
        File.WriteAllBytes(SettingsPath, settings);
        File.WriteAllBytes(HistoryPath, history);
        LoadBoth();
        Assert.True(SettingsStore.IsSaveBlocked);
        Assert.True(PlaybackHistoryStore.IsSaveBlocked);
        await FlushBothAsync();
        Assert.Equal(settings, File.ReadAllBytes(SettingsPath));
        Assert.Equal(history, File.ReadAllBytes(HistoryPath));
    }

    [Fact]
    public void ValidUtf8PreambleKeepsSnapshotsReadable()
    {
        File.WriteAllText(SettingsPath, ValidSettings, Encoding.UTF8);
        File.WriteAllText(HistoryPath, ValidHistory, Encoding.UTF8);
        LoadBoth();
        Assert.False(SettingsStore.IsSaveBlocked);
        Assert.False(PlaybackHistoryStore.IsSaveBlocked);
        Assert.Equal("top", SettingsStore.Current.Theme.Nav);
        Assert.Equal("旧记录", Assert.Single(PlaybackHistoryStore.Snapshot()).Title);
    }

    [Fact]
    public async Task LegacyFilesWithoutVersionKeepReadableFieldsAndCanStillBeSaved()
    {
        File.WriteAllText(SettingsPath, """{"theme":{"nav":"top"},"subtitle":null}""");
        File.WriteAllText(HistoryPath,
            """{"entries":[null,{"path":"D:/old.mp4","title":"旧记录","position":51}]}""");
        LoadBoth();
        Assert.False(SettingsStore.IsSaveBlocked);
        Assert.False(PlaybackHistoryStore.IsSaveBlocked);
        Assert.NotNull(SettingsStore.Current.Subtitle);
        Assert.Equal("top", SettingsStore.Current.Theme.Nav);
        Assert.Equal(51, Assert.Single(PlaybackHistoryStore.Snapshot()).Position);
        SettingsStore.Current.DisclaimerAccepted = true;
        PlaybackHistoryStore.Record("D:/old.mp4", 68, 120);
        await FlushBothAsync();
        LoadBoth();
        Assert.True(SettingsStore.Current.DisclaimerAccepted);
        Assert.Equal(68, Assert.Single(PlaybackHistoryStore.Snapshot()).Position);
    }

    [Fact]
    public async Task MissingFilesPermitNewSnapshotsAfterFailedLoad()
    {
        File.WriteAllText(SettingsPath, "invalid");
        File.WriteAllText(HistoryPath, "invalid");
        LoadBoth();
        Assert.True(SettingsStore.IsSaveBlocked);
        Assert.True(PlaybackHistoryStore.IsSaveBlocked);
        File.Delete(SettingsPath);
        File.Delete(HistoryPath);
        LoadBoth();
        Assert.False(SettingsStore.IsSaveBlocked);
        Assert.False(PlaybackHistoryStore.IsSaveBlocked);
        SettingsStore.Current.DisclaimerAccepted = true;
        SettingsStore.RequestSave();
        PlaybackHistoryStore.Record("D:/created.mp4", 13, 120);
        await FlushBothAsync();
        LoadBoth();
        Assert.True(SettingsStore.Current.DisclaimerAccepted);
        Assert.Equal(13, Assert.Single(PlaybackHistoryStore.Snapshot()).Position);
    }

    private void LoadBoth()
    {
        SettingsStore.LoadFrom(_root);
        PlaybackHistoryStore.LoadFrom(_root);
    }

    private static Task FlushBothAsync() =>
        Task.WhenAll(SettingsStore.SaveNowAsync(), PlaybackHistoryStore.SaveNowAsync());

    public void Dispose()
    {
        SettingsStore.ResetForTests();
        PlaybackHistoryStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_root);
    }
}
