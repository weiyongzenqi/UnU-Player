using UnUPlayer.App.Services;
using UnUPlayer.App.WebDav;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class WebDavSearchSettingsTests : IDisposable
{
    private readonly string _root = TestFiles.CreateDirectory("webdav-search-settings-");

    public WebDavSearchSettingsTests()
    {
        SettingsStore.ResetForTests();
    }

    public void Dispose()
    {
        SettingsStore.ResetForTests();
        TestFiles.TryDeleteDirectory(_root);
    }

    [Fact]
    public void NetworkSettingsNormalizeWebDavSearchPreferences()
    {
        var defaults = new NetworkSettings();
        defaults.Normalize();
        Assert.True(defaults.WebDavEnableSearch);
        Assert.Equal("current_with_depth", defaults.WebDavSearchScope);
        Assert.Equal(3, defaults.WebDavSearchDepthLimit);
        Assert.True(defaults.WebDavSearchIncludeFolders);
        Assert.True(defaults.WebDavSearchIncludeVideos);
        Assert.Equal(30, defaults.WebDavSearchTimeoutSeconds);
        Assert.Equal(100, defaults.WebDavSearchRequestIntervalMs);
        Assert.Equal(500, defaults.WebDavSearchMaxResults);

        var invalid = new NetworkSettings
        {
            WebDavSearchScope = "everywhere",
            WebDavSearchDepthLimit = 99,
            WebDavSearchIncludeFolders = false,
            WebDavSearchIncludeVideos = false,
            WebDavSearchTimeoutSeconds = 7,
            WebDavSearchRequestIntervalMs = -5,
            WebDavSearchMaxResults = 5,
        };
        invalid.Normalize();
        Assert.Equal("current_with_depth", invalid.WebDavSearchScope);
        Assert.Equal(3, invalid.WebDavSearchDepthLimit);
        Assert.True(invalid.WebDavSearchIncludeFolders);
        Assert.True(invalid.WebDavSearchIncludeVideos);
        Assert.Equal(30, invalid.WebDavSearchTimeoutSeconds);
        Assert.Equal(0, invalid.WebDavSearchRequestIntervalMs);
        Assert.Equal(500, invalid.WebDavSearchMaxResults);

        var valid = new NetworkSettings
        {
            WebDavEnableSearch = false,
            WebDavSearchScope = "global",
            WebDavSearchDepthLimit = 10,
            WebDavSearchIncludeFolders = false,
            WebDavSearchIncludeVideos = true,
            WebDavSearchTimeoutSeconds = 0,
            WebDavSearchRequestIntervalMs = 1000,
            WebDavSearchMaxResults = 2000,
        };
        valid.Normalize();
        Assert.False(valid.WebDavEnableSearch);
        Assert.Equal("global", valid.WebDavSearchScope);
        Assert.Equal(10, valid.WebDavSearchDepthLimit);
        Assert.False(valid.WebDavSearchIncludeFolders);
        Assert.True(valid.WebDavSearchIncludeVideos);
        Assert.Equal(0, valid.WebDavSearchTimeoutSeconds);
        Assert.Equal(1000, valid.WebDavSearchRequestIntervalMs);
        Assert.Equal(2000, valid.WebDavSearchMaxResults);
    }

    [Fact]
    public void WebDavSearchOptionsNormalizeInvalidTargetsAndLimits()
    {
        var options = new WebDavSearchOptions(
            TimeoutSeconds: -1,
            RequestIntervalMs: -1,
            MaxResults: 0,
            IncludeFolders: false,
            IncludeVideos: false).Normalize();
        Assert.Equal(0, options.TimeoutSeconds);
        Assert.Equal(0, options.RequestIntervalMs);
        Assert.Equal(1, options.MaxResults);
        Assert.True(options.IncludeFolders);
        Assert.True(options.IncludeVideos);
    }

    [Fact]
    public void WebDavSearchPreferencesPersistAndReload()
    {
        SettingsStore.LoadFrom(_root);
        var network = SettingsStore.Current.Network;
        network.WebDavEnableSearch = false;
        network.WebDavSearchScope = "global";
        network.WebDavSearchDepthLimit = 8;
        network.WebDavSearchIncludeFolders = false;
        network.WebDavSearchIncludeVideos = true;
        network.WebDavSearchTimeoutSeconds = 60;
        network.WebDavSearchRequestIntervalMs = 350;
        network.WebDavSearchMaxResults = 1200;
        SettingsStore.RequestSave();
        SettingsStore.SaveNow();

        SettingsStore.LoadFrom(_root);
        network = SettingsStore.Current.Network;
        Assert.False(network.WebDavEnableSearch);
        Assert.Equal("global", network.WebDavSearchScope);
        Assert.Equal(8, network.WebDavSearchDepthLimit);
        Assert.False(network.WebDavSearchIncludeFolders);
        Assert.True(network.WebDavSearchIncludeVideos);
        Assert.Equal(60, network.WebDavSearchTimeoutSeconds);
        Assert.Equal(350, network.WebDavSearchRequestIntervalMs);
        Assert.Equal(1200, network.WebDavSearchMaxResults);
    }
}
