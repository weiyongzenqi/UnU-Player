using UnUPlayer.App.Library;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class OverlayBackgroundSuppressionTests
{
    [Fact]
    public void ApplyTracksAndUntracksOnlyWhileOverlayActive()
    {
        var tracker = new OverlayBackgroundSuppression<object>();
        var first = new object();
        var second = new object();

        Assert.False(tracker.IsActive);
        Assert.Equal(BackgroundControlAction.SetDesiredState, tracker.Apply(first, desiredEnabled: true));
        Assert.Equal(0, tracker.Count);

        tracker.Begin();
        Assert.True(tracker.IsActive);
        Assert.Equal(BackgroundControlAction.SuppressAndTrack, tracker.Apply(first, desiredEnabled: true));
        Assert.Equal(BackgroundControlAction.SuppressAndTrack, tracker.Apply(first, desiredEnabled: true));
        Assert.Equal(1, tracker.Count);

        Assert.Equal(BackgroundControlAction.SuppressAndUntrack, tracker.Apply(first, desiredEnabled: false));
        Assert.Equal(0, tracker.Count);

        Assert.Equal(BackgroundControlAction.SuppressAndTrack, tracker.Apply(second, desiredEnabled: true));
        var restored = tracker.End();
        Assert.False(tracker.IsActive);
        Assert.Equal(0, tracker.Count);
        Assert.Same(second, Assert.Single(restored));
    }

    [Fact]
    public void TrackIsIdempotentAndForgetRemovesDetachedControl()
    {
        var tracker = new OverlayBackgroundSuppression<object>();
        var control = new object();

        Assert.False(tracker.Track(control));

        tracker.Begin();
        Assert.True(tracker.Track(control));
        Assert.True(tracker.Track(control));
        Assert.Equal(1, tracker.Count);

        tracker.Forget(control);
        Assert.Equal(0, tracker.Count);
        Assert.True(tracker.Track(control));
    }

    [Fact]
    public void EndReturnsSnapshotOnceAndInactiveApplyDoesNotTrack()
    {
        var tracker = new OverlayBackgroundSuppression<object>();
        var control = new object();

        tracker.Begin();
        Assert.True(tracker.Track(control));
        var first = tracker.End();
        Assert.Same(control, Assert.Single(first));

        Assert.Empty(tracker.End());
        Assert.False(tracker.Track(control));
        Assert.Equal(BackgroundControlAction.SetDesiredState, tracker.Apply(control, desiredEnabled: true));
        Assert.Equal(0, tracker.Count);
    }
}
