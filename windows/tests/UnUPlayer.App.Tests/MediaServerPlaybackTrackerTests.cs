using UnUPlayer.App.MediaServer;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class MediaServerPlaybackTrackerTests
{
    private static MediaServerPlaybackBinding Binding() => new(
        MediaServerVendor.Jellyfin,
        "conn-1",
        "srv",
        "user",
        "item-1",
        "source-1",
        "play-1",
        MediaServerPlayMethod.DirectPlay);

    private static MediaServerSession Session(
        string token = "token-1",
        MediaServerVendor vendor = MediaServerVendor.Jellyfin,
        string? connectionId = "conn-1",
        string serverId = "srv",
        string userId = "user") => new(
        vendor,
        "https://media.example.test/jellyfin",
        serverId,
        "10.0",
        userId,
        "alice",
        token,
        new MediaServerClientIdentity("UnU Player", "0.2.5", "客厅", "device-1"),
        connectionId);

    private static MediaServerPlaybackTracker Tracker(
        TrackingApi api,
        Func<CancellationToken, Task<MediaServerSession>>? sessionFactory = null,
        int maxStartedAttempts = 1,
        int startedRetryDelayMs = 5,
        int maxStartedRetryDelayMs = 20) =>
        new(
            Binding(),
            sessionFactory ?? (_ => Task.FromResult(Session())),
            _ => api,
            maxStartedAttempts: maxStartedAttempts,
            startedRetryDelayMs: startedRetryDelayMs,
            maxStartedRetryDelayMs: maxStartedRetryDelayMs);

    private static MediaServerPlaybackState State(long positionMs, bool paused = false, bool muted = false) =>
        Binding().CreateState(positionMs, paused, muted);

    [Fact]
    public void BindingValidatesFieldsMapsStateAndRedactsPlaySession()
    {
        var binding = Binding();
        binding.Validate();
        var nullPlaySession = binding with { PlaySessionId = null };
        nullPlaySession.Validate();
        var state = nullPlaySession.CreateState(-25, isPaused: true, isMuted: true);
        Assert.Equal(0, state.PositionMs);
        Assert.Equal("item-1", state.ItemId);
        Assert.Equal("source-1", state.MediaSourceId);
        Assert.Null(state.PlaySessionId);
        Assert.Null(state.AudioStreamIndex);
        Assert.Null(state.SubtitleStreamIndex);
        Assert.Equal(MediaServerPlayMethod.DirectPlay, state.PlayMethod);
        Assert.True(state.IsPaused);
        Assert.True(state.IsMuted);
        Assert.True(state.CanSeek);

        var text = binding.ToString();
        Assert.Contains("PlaySessionId=<redacted>", text);
        Assert.DoesNotContain("play-1", text);

        Assert.Throws<ArgumentException>(() => (binding with { Vendor = (MediaServerVendor)99 }).Validate());
        Assert.Throws<ArgumentException>(() => (binding with { ConnectionId = " " }).Validate());
        Assert.Throws<ArgumentException>(() => (binding with { ServerId = "" }).Validate());
        Assert.Throws<ArgumentException>(() => (binding with { UserId = "\t" }).Validate());
        Assert.Throws<ArgumentException>(() => (binding with { ItemId = "" }).Validate());
        Assert.Throws<ArgumentException>(() => (binding with { MediaSourceId = "" }).Validate());
        Assert.Throws<ArgumentException>(() => (binding with { PlayMethod = (MediaServerPlayMethod)99 }).Validate());
    }

    [Fact]
    public async Task TrackerReportsStartedProgressAndStopsOnce()
    {
        var api = new TrackingApi();
        var tracker = Tracker(api);
        await tracker.StartAsync(State(1000));
        await tracker.StartAsync(State(1000));
        await tracker.ReportProgressAsync(State(2000, paused: true));
        await tracker.StopAsync(State(3000), failed: false);

        Assert.Equal(
            [
                "started:token-1:1000",
                "progress:token-1:2000:True",
                "stopped:token-1:3000:False",
            ],
            api.Calls);

        await tracker.ReportProgressAsync(State(4000));
        await tracker.StopAsync(State(4000), failed: true);
        Assert.Equal(3, api.Calls.Count);
    }

    [Fact]
    public async Task TrackerRunsNetworkWorkOffCallingThread()
    {
        var api = new TrackingApi();
        var hookThread = 0;
        api.StartedHook = (_, _, _) =>
        {
            hookThread = Environment.CurrentManagedThreadId;
            return Task.CompletedTask;
        };
        var tracker = Tracker(api);
        var callerThread = 0;
        Task? startTask = null;
        var thread = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            startTask = tracker.StartAsync(State(10));
        });
        thread.Start();
        thread.Join();
        await startTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(callerThread, hookThread);
        await tracker.StopAsync(State(20)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TrackerQueuesProgressUntilStartedAndDropsWhenStartFails()
    {
        var api = new TrackingApi();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.StartedHook = (_, _, _) =>
        {
            entered.TrySetResult();
            return release.Task;
        };
        var tracker = Tracker(api);
        var startTask = tracker.StartAsync(State(10));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var progressTask = tracker.ReportProgressAsync(State(20));
        Assert.DoesNotContain(api.Calls, call => call.StartsWith("progress:", StringComparison.Ordinal));
        release.TrySetResult();
        await Task.WhenAll(startTask, progressTask).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            ["started:token-1:10", "progress:token-1:20:False"],
            api.Calls);

        var failedApi = new TrackingApi { StartFailuresRemaining = 1 };
        var failedTracker = Tracker(failedApi);
        await failedTracker.StartAsync(State(10));
        await failedTracker.ReportProgressAsync(State(20));
        await failedTracker.StopAsync(State(30));
        Assert.Single(failedApi.Calls);
        Assert.StartsWith("started:", failedApi.Calls[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrackerRetriesStartedAndSessionCreationAndCancelsOnStop()
    {
        var api = new TrackingApi { StartFailuresRemaining = 2 };
        var tracker = Tracker(api, maxStartedAttempts: 3);
        await tracker.StartAsync(State(10));
        Assert.Equal(3, api.Calls.Count(call => call.StartsWith("started:", StringComparison.Ordinal)));
        Assert.Equal("started:token-1:10", api.Calls[^1]);
        await tracker.StopAsync(State(15));
        Assert.Equal("stopped:token-1:15:False", api.Calls[^1]);

        var factoryCalls = 0;
        var creationApi = new TrackingApi();
        var creationTracker = Tracker(
            creationApi,
            _ =>
            {
                factoryCalls++;
                if (factoryCalls < 3) throw new IOException("session creation failed");
                return Task.FromResult(Session());
            },
            maxStartedAttempts: 3);
        await creationTracker.StartAsync(State(20));
        Assert.Equal(3, factoryCalls);
        Assert.Equal("started:token-1:20", creationApi.Calls.Single());

        var cancelApi = new TrackingApi();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cancelApi.StartedHook = (_, _, _) =>
        {
            entered.TrySetResult();
            throw new MediaServerException("start-failed");
        };
        var cancelTracker = Tracker(
            cancelApi,
            maxStartedAttempts: 5,
            startedRetryDelayMs: 5_000,
            maxStartedRetryDelayMs: 5_000);
        var startTask = cancelTracker.StartAsync(State(10));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopTask = cancelTracker.StopAsync(State(12), failed: true);
        await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(cancelApi.Calls);
        Assert.StartsWith("started:", cancelApi.Calls[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task TrackerRefreshesSessionOnUnauthorizedForStartedProgressAndStop()
    {
        var api = new TrackingApi
        {
            StartedUnauthorizedOnce = true,
            ProgressUnauthorizedOnce = true,
            StoppedUnauthorizedOnce = true,
        };
        var factoryCalls = 0;
        var tracker = Tracker(
            api,
            _ =>
            {
                factoryCalls++;
                return Task.FromResult(Session($"token-{factoryCalls}"));
            },
            maxStartedAttempts: 1);
        await tracker.StartAsync(State(10));
        await tracker.ReportProgressAsync(State(20));
        await tracker.StopAsync(State(30));

        Assert.Equal(
            [
                "started:token-1:10",
                "started:token-2:10",
                "progress:token-2:20:False",
                "progress:token-3:20:False",
                "stopped:token-3:30:False",
                "stopped:token-4:30:False",
            ],
            api.Calls);
        Assert.Equal(4, factoryCalls);
    }

    [Fact]
    public async Task TrackerStopsRetryWhenRefreshKeepsSameTokenOrFails()
    {
        var sameApi = new TrackingApi { StartedUnauthorizedOnce = true };
        var sameFactoryCalls = 0;
        var sameTracker = Tracker(
            sameApi,
            _ =>
            {
                sameFactoryCalls++;
                return Task.FromResult(Session("same-token"));
            },
            maxStartedAttempts: 5);
        await sameTracker.StartAsync(State(10));
        Assert.Equal(2, sameFactoryCalls);
        Assert.Equal(["started:same-token:10"], sameApi.Calls);
        await sameTracker.StopAsync(State(20));
        Assert.Equal(["started:same-token:10"], sameApi.Calls);

        var failedApi = new TrackingApi { ProgressUnauthorizedOnce = true };
        var failedFactoryCalls = 0;
        var failedTracker = Tracker(
            failedApi,
            _ =>
            {
                failedFactoryCalls++;
                if (failedFactoryCalls == 1) return Task.FromResult(Session());
                throw new IOException("refresh failed");
            });
        await failedTracker.StartAsync(State(10));
        await failedTracker.ReportProgressAsync(State(20));
        Assert.Equal(2, failedFactoryCalls);
        Assert.Equal(
            ["started:token-1:10", "progress:token-1:20:False"],
            failedApi.Calls);
        await failedTracker.StopAsync(State(30));
        Assert.Equal("stopped:token-1:30:False", failedApi.Calls[^1]);
    }

    [Fact]
    public async Task TrackerConcurrentStopSendsOnceAndSurvivesCancelCallbackFailure()
    {
        var api = new TrackingApi();
        var stopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.StoppedHook = async (_, _, _, _) =>
        {
            stopEntered.TrySetResult();
            await stopRelease.Task;
        };
        var tracker = Tracker(api);
        await tracker.StartAsync(State(10));
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop1 = Task.Run(async () =>
        {
            await barrier.Task;
            return tracker.StopAsync(State(20), failed: true);
        });
        var stop2 = Task.Run(async () =>
        {
            await barrier.Task;
            return tracker.StopAsync(State(21), failed: true);
        });
        barrier.TrySetResult();
        var results = await Task.WhenAll(stop1, stop2).WaitAsync(TimeSpan.FromSeconds(5));
        await stopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(results[0].IsCompleted);
        Assert.False(results[1].IsCompleted);
        stopRelease.TrySetResult();
        await Task.WhenAll(results).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(api.Calls, call => call.StartsWith("stopped:", StringComparison.Ordinal));
        Assert.Contains(api.Calls, call => call.EndsWith(":True", StringComparison.Ordinal));

        var callbackApi = new TrackingApi();
        var startedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        callbackApi.StartedHook = (_, _, _) =>
        {
            startedSignal.TrySetResult();
            throw new MediaServerException("start-failed");
        };
        var callbackTracker = Tracker(
            callbackApi,
            ct =>
            {
                ct.Register(() => throw new InvalidOperationException("cancel-callback"));
                return Task.FromResult(Session());
            },
            maxStartedAttempts: 5,
            startedRetryDelayMs: 5_000,
            maxStartedRetryDelayMs: 5_000);
        var startTask = callbackTracker.StartAsync(State(10));
        await startedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await callbackTracker.StopAsync(State(20), failed: true).WaitAsync(TimeSpan.FromSeconds(5));
        await startTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(callbackApi.Calls);
    }

    [Fact]
    public async Task TrackerCoalescesProgressWhilePreviousProgressIsInFlight()
    {
        var api = new TrackingApi();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.ProgressHook = async (_, state, _) =>
        {
            if (state.PositionMs == 100)
            {
                entered.TrySetResult();
                await release.Task;
            }
        };
        var tracker = Tracker(api);
        await tracker.StartAsync(State(0));
        var p1 = tracker.ReportProgressAsync(State(100));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var p2 = tracker.ReportProgressAsync(State(200));
        var p3 = tracker.ReportProgressAsync(State(300));
        var p4 = tracker.ReportProgressAsync(State(400));
        release.TrySetResult();
        await Task.WhenAll(p1, p2, p3, p4).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            [
                "started:token-1:0",
                "progress:token-1:100:False",
                "progress:token-1:400:False",
            ],
            api.Calls);
        await tracker.StopAsync(State(500)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TrackerContinuesDrainToLatestPendingProgressAfterFailure()
    {
        var api = new TrackingApi();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.ProgressHook = async (_, state, _) =>
        {
            if (state.PositionMs == 100)
            {
                entered.TrySetResult();
                await release.Task;
                throw new MediaServerException("progress-failed");
            }
        };
        var tracker = Tracker(api);
        await tracker.StartAsync(State(0));
        var p1 = tracker.ReportProgressAsync(State(100));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var p2 = tracker.ReportProgressAsync(State(200));
        var p3 = tracker.ReportProgressAsync(State(300));
        release.TrySetResult();
        await Task.WhenAll(p1, p2, p3).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(
            [
                "started:token-1:0",
                "progress:token-1:100:False",
                "progress:token-1:300:False",
            ],
            api.Calls);
        await tracker.StopAsync(State(400)).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TrackerRejectsSessionIdentityMismatchAndWrongApiVendorWithoutRetry()
    {
        var mismatches = new[]
        {
            Session(vendor: MediaServerVendor.Emby),
            Session(connectionId: "other-conn"),
            Session(connectionId: null),
            Session(serverId: "other-server"),
            Session(userId: "other-user"),
        };
        foreach (var session in mismatches)
        {
            var api = new TrackingApi();
            var factoryCalls = 0;
            var tracker = Tracker(
                api,
                _ =>
                {
                    factoryCalls++;
                    return Task.FromResult(session);
                },
                maxStartedAttempts: 5);
            await tracker.StartAsync(State(10));
            Assert.Empty(api.Calls);
            Assert.Equal(1, factoryCalls);
        }

        var wrongVendorApi = new TrackingApi { Vendor = MediaServerVendor.Emby };
        var wrongVendorFactoryCalls = 0;
        var wrongVendorTracker = Tracker(
            wrongVendorApi,
            _ =>
            {
                wrongVendorFactoryCalls++;
                return Task.FromResult(Session());
            },
            maxStartedAttempts: 5);
        await wrongVendorTracker.StartAsync(State(10));
        Assert.Empty(wrongVendorApi.Calls);
        Assert.Equal(1, wrongVendorFactoryCalls);
    }

    private sealed class TrackingApi : MediaServerApi
    {
        public List<string> Calls { get; } = [];
        public int StartFailuresRemaining { get; set; }
        public bool StartedUnauthorizedOnce { get; set; }
        public bool ProgressUnauthorizedOnce { get; set; }
        public bool StoppedUnauthorizedOnce { get; set; }
        public MediaServerVendor Vendor { get; set; } = MediaServerVendor.Jellyfin;
        public Func<MediaServerSession, MediaServerPlaybackState, CancellationToken, Task>? StartedHook { get; set; }
        public Func<MediaServerSession, MediaServerPlaybackState, CancellationToken, Task>? ProgressHook { get; set; }
        public Func<MediaServerSession, MediaServerPlaybackState, bool, CancellationToken, Task>? StoppedHook { get; set; }

        public Task ReportPlaybackStartedAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default)
        {
            Calls.Add($"started:{session.AccessToken}:{state.PositionMs}");
            if (StartedHook is not null) return StartedHook(session, state, ct);
            if (StartFailuresRemaining > 0)
            {
                StartFailuresRemaining--;
                throw new MediaServerException("start-failed");
            }
            if (StartedUnauthorizedOnce)
            {
                StartedUnauthorizedOnce = false;
                throw new MediaServerHttpException("started", 401);
            }
            return Task.CompletedTask;
        }

        public Task ReportPlaybackProgressAsync(MediaServerSession session, MediaServerPlaybackState state, CancellationToken ct = default)
        {
            Calls.Add($"progress:{session.AccessToken}:{state.PositionMs}:{state.IsPaused}");
            if (ProgressHook is not null) return ProgressHook(session, state, ct);
            if (ProgressUnauthorizedOnce)
            {
                ProgressUnauthorizedOnce = false;
                throw new MediaServerHttpException("progress", 401);
            }
            return Task.CompletedTask;
        }

        public Task ReportPlaybackStoppedAsync(MediaServerSession session, MediaServerPlaybackState state, bool failed, CancellationToken ct = default)
        {
            Calls.Add($"stopped:{session.AccessToken}:{state.PositionMs}:{failed}");
            if (StoppedHook is not null) return StoppedHook(session, state, failed, ct);
            if (StoppedUnauthorizedOnce)
            {
                StoppedUnauthorizedOnce = false;
                throw new MediaServerHttpException("stopped", 401);
            }
            return Task.CompletedTask;
        }

        public Task<MediaServerPublicInfo> GetPublicInfoAsync(string baseUrl, bool allowCleartext = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerSession> AuthenticateAsync(string baseUrl, string username, string password, MediaServerClientIdentity client, bool allowCleartext = false, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaServerLibrary>> ListLibrariesAsync(MediaServerSession session, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPage<MediaServerItem>> ListItemsAsync(MediaServerSession session, MediaServerItemsQuery query, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerItemDetail> GetItemDetailAsync(MediaServerSession session, string itemId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackInfo> GetPlaybackInfoAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<MediaServerPlaybackPlan> PreparePlaybackAsync(MediaServerSession session, MediaServerPlaybackRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public MediaServerImageRequest ImageRequest(MediaServerSession session, string itemId, MediaServerImageType imageType = MediaServerImageType.Primary, int? imageIndex = null, string? imageTag = null, int? maxWidth = null, int? maxHeight = null) => throw new NotSupportedException();
        public Task LogoutAsync(MediaServerSession session, CancellationToken ct = default) => Task.CompletedTask;
    }
}
