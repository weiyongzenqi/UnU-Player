using UnUPlayer.App.Services;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class SingleInstanceTests
{
    [Fact]
    public void DefaultDataRootKeepsInstallerCompatibleMutexAndPipeNames()
    {
        Assert.Equal(SingleInstanceManager.DefaultMutexName, SingleInstanceManager.MutexNameForDataRoot(AppPaths.DefaultDataRoot));
        Assert.Equal(SingleInstanceManager.DefaultPipeName, SingleInstanceManager.PipeNameForDataRoot(AppPaths.DefaultDataRoot));
        Assert.Equal("UnUPlayerDesktop_A720D50AE10E4C63BDE2B4D37D10E606", SingleInstanceManager.DefaultMutexName);
        Assert.Equal("UnU-Player.Activation.A720D50A-E10E-4C63-BDE2-B4D37D10E606", SingleInstanceManager.DefaultPipeName);
    }

    [Fact]
    public void DifferentDataRootsUseDistinctInstanceIdentity()
    {
        var firstMutex = SingleInstanceManager.MutexNameForDataRoot("C:/UnU-Player-Tests/instance-a");
        var secondMutex = SingleInstanceManager.MutexNameForDataRoot("C:/UnU-Player-Tests/instance-b");
        var firstPipe = SingleInstanceManager.PipeNameForDataRoot("C:/UnU-Player-Tests/instance-a");
        var secondPipe = SingleInstanceManager.PipeNameForDataRoot("C:/UnU-Player-Tests/instance-b");

        Assert.NotEqual(firstMutex, secondMutex);
        Assert.NotEqual(firstPipe, secondPipe);
        Assert.NotEqual(SingleInstanceManager.DefaultMutexName, firstMutex);
        Assert.NotEqual(SingleInstanceManager.DefaultPipeName, firstPipe);
        Assert.StartsWith(SingleInstanceManager.DefaultMutexName + "_", firstMutex);
        Assert.StartsWith(SingleInstanceManager.DefaultPipeName + ".", firstPipe);
    }

    [Fact]
    public void DataRootIdentityNormalizesCaseAndTrailingSeparators()
    {
        var lower = SingleInstanceManager.MutexNameForDataRoot("C:/UnU-Player-Tests/Instance-A/");
        var upper = SingleInstanceManager.MutexNameForDataRoot("c:\\unu-player-tests\\instance-a");
        Assert.Equal(lower, upper);
        Assert.Equal(
            SingleInstanceManager.PipeNameForDataRoot("C:/UnU-Player-Tests/Instance-A/"),
            SingleInstanceManager.PipeNameForDataRoot("c:\\unu-player-tests\\instance-a"));
    }
}
