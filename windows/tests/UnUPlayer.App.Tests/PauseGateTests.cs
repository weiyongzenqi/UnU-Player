using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PauseGateTests
{
    [Fact]
    public void GateReleasesOnlyForCurrentGenerationAfterFileStarted()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(1));
        Assert.True(gate.IsActive);
        var beforeArm = gate.CaptureFrameToken();
        gate.OnFileStarted(1);
        var armed = gate.CaptureFrameToken();
        Assert.True(armed.Armed);
        Assert.Equal(0, gate.TryReleaseOnPresent(1, beforeArm));
        Assert.Equal(0, gate.TryReleaseOnPresent(99, armed));
        Assert.Equal(1, gate.TryReleaseOnPresent(1, armed));
        Assert.False(gate.IsActive);
        Assert.Equal(0, gate.TryReleaseOnPresent(1, armed));
    }

    [Fact]
    public void GateReleasesImmediatelyWhenNoVideoTrack()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(1));
        Assert.True(gate.OnFileLoaded(1, hasVideoTrack: false));
        Assert.False(gate.IsActive);
        Assert.Equal(0, gate.PendingGeneration);
    }

    [Fact]
    public void UserPauseDuringGateCancelsGateWithoutInvertedUiEvent()
    {
        var gate = new PauseGate();
        Assert.False(gate.RequestPause(true));
        Assert.False(gate.BeginLoad(1));
        Assert.True(gate.ShouldPublishPause(true));
        Assert.False(gate.ShouldPublishPause(false));

        gate.RequestPause(false);
        Assert.True(gate.BeginLoad(2));
        gate.OnFileStarted(2);
        Assert.True(gate.ShouldPublishPause(false));
        Assert.True(gate.RequestPause(true));
        Assert.False(gate.IsActive);
        Assert.True(gate.UserPaused);
        Assert.True(gate.ShouldPublishPause(true));
    }

    [Fact]
    public void SecondLoadResetsGateAndStaleGenerationCannotCancel()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(1));
        gate.OnFileStarted(1);
        var oldToken = gate.CaptureFrameToken();
        Assert.True(gate.BeginLoad(2));
        Assert.Equal(0, gate.TryReleaseOnPresent(1, oldToken));
        Assert.False(gate.CancelForGeneration(1));
        Assert.True(gate.IsActive);
        Assert.Equal(2, gate.PendingGeneration);
        gate.OnFileStarted(2);
        var newToken = gate.CaptureFrameToken();
        Assert.Equal(0, gate.TryReleaseOnPresent(2, oldToken));
        Assert.Equal(2, gate.TryReleaseOnPresent(2, newToken));
        Assert.False(gate.CancelForGeneration(2));
    }

    [Fact]
    public void ArmFailureAndTimeoutCancelClearState()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(1));
        gate.ArmFailed();
        Assert.False(gate.IsActive);
        Assert.Equal(0, gate.PendingGeneration);
        Assert.False(gate.CancelForGeneration(1));

        Assert.True(gate.BeginLoad(2));
        Assert.False(gate.CancelForGeneration(1));
        Assert.True(gate.IsActive);
        Assert.True(gate.CancelForGeneration(2));
        Assert.False(gate.IsActive);
    }

    [Fact]
    public void FrameTokenCapturedBeforeNewLoadCannotReleaseNewGate()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(1));
        gate.OnFileStarted(1);
        var oldToken = gate.CaptureFrameToken();
        Assert.True(gate.BeginLoad(2));
        gate.OnFileStarted(2);
        Assert.Equal(0, gate.TryReleaseOnPresent(2, oldToken));
        var token2 = gate.CaptureFrameToken();
        Assert.Equal(2, gate.TryReleaseOnPresent(2, token2));
    }

    [Fact]
    public void FrameStartedBeforeArmCannotReleaseEvenAfterArming()
    {
        var gate = new PauseGate();
        Assert.True(gate.BeginLoad(5));
        var token = gate.CaptureFrameToken();
        Assert.False(token.Armed);
        Assert.False(gate.OnFileLoaded(5, hasVideoTrack: true));
        Assert.Equal(0, gate.TryReleaseOnPresent(5, token));
        Assert.True(gate.IsActive);
        var armed = gate.CaptureFrameToken();
        Assert.Equal(5, gate.TryReleaseOnPresent(5, armed));
    }
}
