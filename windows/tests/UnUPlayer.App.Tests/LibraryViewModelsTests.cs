using System.Reflection;
using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class LibraryViewModelsTests
{
    [Fact]
    public void EpisodeThumbnailUpdateResetsLazySourceAndHonorsHiddenToggle()
    {
        var episode = new LibraryEpisodeRecord(
            "ep-1",
            "season-1",
            1,
            1,
            @"D:\Media\Show\E01.mkv",
            "E01.mkv",
            null,
            null,
            123,
            null,
            null,
            null,
            null,
            null,
            null);
        var item = new LibraryEpisodeItem { Episode = episode, ShowThumbnail = true };
        var changes = new List<string?>();
        item.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        item.UpdateThumbnail(@"C:\missing\new.jpg");
        Assert.Equal(@"C:\missing\new.jpg", item.ThumbnailPath);
        Assert.Contains(nameof(LibraryEpisodeItem.ThumbSource), changes);
        Assert.False(ReadPrivateBool(item, "_thumbLoaded"));
        Assert.Null(ReadPrivateField(item, "_thumbSource"));

        item.SetShowThumbnail(false);
        Assert.Null(item.ThumbSource);
        Assert.False(ReadPrivateBool(item, "_thumbLoaded"));
        Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, item.ThumbnailVisibility);
        Assert.Contains(nameof(LibraryEpisodeItem.ThumbSource), changes);
    }

    private static bool ReadPrivateBool(object target, string fieldName) =>
        (bool)(typeof(LibraryEpisodeItem)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target) ?? false);

    private static object? ReadPrivateField(object target, string fieldName) =>
        typeof(LibraryEpisodeItem)
            .GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(target);

    [Fact]
    public void BuildPosterFileUriEscapesLocalPathSpecialCharacters()
    {
        var root = TestFiles.CreateDirectory("library-poster-uri-");
        try
        {
            var path = Path.Combine(root, "番剧 #1 100% 完结?.jpg");
            var uri = LibraryPosterCard.BuildPosterFileUri(path);
            Assert.True(uri.IsFile);
            Assert.Contains("%23", uri.AbsoluteUri);
            Assert.Contains("%25", uri.AbsoluteUri);
            Assert.Contains("%3F", uri.AbsoluteUri);
            Assert.Equal(Path.GetFullPath(path), uri.LocalPath);

            var unc = LibraryPosterCard.BuildPosterFileUri(@"\\nas\share\番剧 #1\poster.jpg");
            Assert.True(unc.IsFile);
            Assert.Equal("nas", unc.Host);
            Assert.Contains("%23", unc.AbsoluteUri);
            Assert.Equal(@"\\nas\share\番剧 #1\poster.jpg", unc.LocalPath);
            Assert.Throws<UriFormatException>(() =>
                LibraryPosterCard.BuildPosterFileUri(@"\\bad%host\share\poster.jpg"));
        }
        finally
        {
            TestFiles.TryDeleteDirectory(root);
        }
    }
}
