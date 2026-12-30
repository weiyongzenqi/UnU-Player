using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SettingsStoreSaveFailureTests : IDisposable
{
    private readonly string _root = TestFiles.CreateDirectory("settings-save-failure-");

    public SettingsStoreSaveFailureTests()
    {
        SettingsStore.ResetForTests();
    }

    public void Dispose()
    {
        SettingsStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_root);
    }

    [Fact]
    public async Task FailedBackgroundWriteReportsFailureAndRetryPersistsLatestSnapshot()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        const string originalSettings = """{"version":1,"theme":{"nav":"top"}}""";
        File.WriteAllText(settingsPath, originalSettings);
        SettingsStore.LoadFrom(_root);
        var failureSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnSaveStateChanged()
        {
            if (SettingsStore.HasSaveFailure) failureSignal.TrySetResult();
        }
        SettingsStore.SaveStateChanged += OnSaveStateChanged;
        try
        {
            using (var hold = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                SettingsStore.Current.Theme.Nav = "sidebar";
                SettingsStore.RequestSave();
                await failureSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(SettingsStore.HasSaveFailure);
                Assert.Equal(originalSettings, File.ReadAllText(settingsPath));

                Assert.False(await SettingsStore.SaveNowAsync());
                Assert.True(SettingsStore.HasSaveFailure);
            }

            Assert.True(await SettingsStore.SaveNowAsync());
            Assert.False(SettingsStore.HasSaveFailure);
            SettingsStore.LoadFrom(_root);
            Assert.Equal("sidebar", SettingsStore.Current.Theme.Nav);
        }
        finally
        {
            SettingsStore.SaveStateChanged -= OnSaveStateChanged;
        }
    }
}
