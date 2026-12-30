using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PackageSmokeTests : IDisposable
{
    private readonly LaunchOptions _options = AppPaths.Options;
    private readonly string _dataRoot = AppPaths.DataRoot;
    private readonly bool _portable = AppPaths.IsPortable;
    private readonly string _root = TestFiles.CreateDirectory("package-smoke-");

    [Fact]
    public void OnlyAChildRuntimeDirectoryMovesThePortableRootToTheExecutable()
    {
        var exe = Path.Combine(_root, "UnU-Player.exe");
        Assert.Equal(_root, AppPaths.ExecutableDirectory(exe, Path.Combine(_root, "app") + Path.DirectorySeparatorChar));
        Assert.Equal(_root, AppPaths.ExecutableDirectory(exe, _root));
        var unrelated = Path.Combine(_root, "other", "app");
        Assert.Equal(unrelated, AppPaths.ExecutableDirectory(exe, unrelated));
        Assert.Equal(unrelated, AppPaths.ExecutableDirectory(null, unrelated));
    }

    [Fact]
    public void RequiresExplicitSmokeAndDataDirectory()
    {
        var target = Path.Combine(_root, "new");
        AppPaths.Initialize(["--smoke-package", "--data-dir", target], _root);
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
        AppPaths.Initialize(["--smoke-exercise", "--smoke-package", "--data-dir", target], _root);
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
        AppPaths.Initialize(["--smoke", "--smoke-package", "--portable"], _root);
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
        AppPaths.Initialize(["--smoke", "--data-dir", "--smoke-package"], _root);
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
        Assert.False(Directory.Exists(target));
    }

    [Fact]
    public void OnlyAcceptsFreshLocalDirectoryAndRechecksBeforeUse()
    {
        var target = Path.Combine(_root, "新目录");
        AppPaths.Initialize(["--smoke", "--smoke-package", $"--data-dir={target}"], _root);
        Assert.True(AppPaths.Options.SmokePackage);
        Assert.True(AppPaths.ValidatePackageSmoke(out var error), error);
        Assert.False(Directory.Exists(target));
        Directory.CreateDirectory(target);
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
        var marker = Path.Combine(target, "settings.json");
        File.WriteAllText(marker, "原始内容");
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
        Assert.Equal("原始内容", File.ReadAllText(marker));
        AppPaths.Initialize(["--smoke", "--smoke-package", "--data-dir", AppPaths.DefaultDataRoot], _root);
        Assert.False(AppPaths.ValidatePackageSmoke(out _));
    }

    [Fact]
    public void NormalSmokeStillAcceptsExistingDirectory()
    {
        AppPaths.Initialize(["--smoke-exercise", "--data-dir", _root], _root);
        Assert.True(AppPaths.Options.Smoke);
        Assert.False(AppPaths.Options.SmokePackage);
        Assert.True(AppPaths.ValidatePackageSmoke(out _));
    }

    public void Dispose()
    {
        AppPaths.RestoreState(_options, _dataRoot, _portable);
        TestFiles.TryDeleteDirectory(_root);
    }
}
