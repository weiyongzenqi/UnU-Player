using UnUPlayer.App.Player;
using Xunit;

namespace UnUPlayer.App.Tests;

public sealed class PlayerLifecycleTests
{
    [Fact]
    public async Task OnlySuccessfulCoreAndRendererCanPublishReadiness()
    {
        var startup = new PlayerStartup();
        Assert.False(startup.RendererInitialized());
        Assert.True(startup.CoreInitialized());
        Assert.True(startup.WaitForCore(0));
        Assert.False(startup.ReadyTask.IsCompleted);
        Assert.True(startup.RendererInitialized());
        await startup.ReadyTask;
        Assert.True(startup.TryStop(null));
        Assert.False(startup.WaitForCore(0));
        Assert.False(startup.TryStop(null));
        Assert.True(startup.StopToken.IsCancellationRequested);
    }

    [Fact]
    public async Task InitializationFailureRejectsLateSuccessAndPreservesFirstError()
    {
        var startup = new PlayerStartup();
        var failure = new InvalidOperationException("初始化失败");
        Assert.True(startup.TryStop(failure));
        Assert.False(startup.WaitForCore(0));
        Assert.False(startup.CoreInitialized());
        Assert.False(startup.RendererInitialized());
        Assert.False(startup.TryStop(null));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => startup.ReadyTask));
    }

    [Fact]
    public async Task TimeoutPreventsLateCoreFromEnablingRenderer()
    {
        var startup = new PlayerStartup();
        var timeout = Assert.Throws<TimeoutException>(() => startup.WaitForCore(0));
        Assert.False(startup.CoreInitialized());
        Assert.False(startup.RendererInitialized());
        Assert.True(startup.TryStop(timeout));
        Assert.Same(timeout, await Assert.ThrowsAsync<TimeoutException>(() => startup.ReadyTask));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingDuringEitherStartupStageCancelsReadiness(bool coreReady)
    {
        var startup = new PlayerStartup();
        if (coreReady) Assert.True(startup.CoreInitialized());
        Assert.True(startup.TryStop(null));
        Assert.False(startup.WaitForCore(0));
        Assert.False(startup.RendererInitialized());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.ReadyTask);
    }

    [Fact]
    public void OnlyRunningSessionAcceptsLoadCommands()
    {
        var startup = new PlayerStartup();
        var accepted = 0;
        Assert.False(startup.TryQueueLoad(() => accepted++));
        Assert.True(startup.CoreInitialized());
        Assert.False(startup.TryQueueLoad(() => accepted++));
        Assert.True(startup.RendererInitialized());
        Assert.True(startup.TryQueueLoad(() => accepted++));
        Assert.True(startup.TryStop(null));
        Assert.False(startup.TryQueueLoad(() => accepted++));
        Assert.Equal(1, accepted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureDuringThreadStartOnlyWaitsForStartedThreads(bool eventsStarted)
    {
        var startup = new PlayerStartup();
        var error = Assert.Throws<InvalidOperationException>(() => startup.StartThreads(
            () => { if (!eventsStarted) throw new InvalidOperationException(); },
            () => throw new InvalidOperationException()));
        Assert.True(startup.TryStop(error));
        Assert.Equal(eventsStarted, startup.EventThreadStarted);
        Assert.False(startup.RenderThreadStarted);
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(() => startup.ReadyTask));
    }

    [Fact]
    public void DisposingUnstartedSessionPreventsLateStart()
    {
        var startup = new PlayerStartup();
        Assert.True(startup.TryStop(null));
        startup.StartThreads(() => Assert.Fail(), () => Assert.Fail());
        Assert.False(startup.EventThreadStarted);
        Assert.False(startup.RenderThreadStarted);
    }

    [Fact]
    public void BindingReleasesOnceOnSuccessRejectionAndNativeError()
    {
        var fake = new FakePanel();
        var binding = fake.Binding(action => { action(); return true; });
        binding.Apply(2, 1, 0, CancellationToken.None);
        binding.Apply(0, 0, 0, CancellationToken.None);
        Assert.Equal(new nint[] { 2, 0 }, fake.Bound);
        Assert.Equal(new nint[] { 2, 1 }, fake.Retained);
        Assert.Equal(new nint[] { 1, 2 }, fake.Released);

        Assert.Throws<InvalidOperationException>(() =>
            fake.Binding(_ => false).Apply(3, 0, 5000, CancellationToken.None));
        fake.DuringBind = _ => throw new IOException("挂载失败");
        Assert.Throws<IOException>(() => binding.Apply(4, 0, 0, CancellationToken.None));
        Assert.Equal(new nint[] { 1, 2, 3, 4 }, fake.Released);
        Assert.Empty(fake.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredQueuedAttachAndDetachNeverTouchPanel(bool detach)
    {
        Action? queued = null;
        var fake = new FakePanel();
        var binding = fake.Binding(action => { queued = action; return true; });
        Assert.Throws<TimeoutException>(() => binding.Apply(detach ? 0 : 2, 0, 0, CancellationToken.None));
        Assert.NotNull(queued);
        Assert.Equal(detach ? Array.Empty<nint>() : new nint[] { 2 }, fake.Released);
        queued();
        Assert.Empty(fake.Bound);
        Assert.Equal(fake.Retained, fake.Released);
    }

    [Fact]
    public void ClosingBeforeUiDispatchRevokesQueuedAttach()
    {
        using var stop = new CancellationTokenSource();
        var fake = new FakePanel();
        Action? queued = null;
        var binding = fake.Binding(action => { queued = action; stop.Cancel(); return true; });
        Assert.ThrowsAny<OperationCanceledException>(() => binding.Apply(2, 0, 5000, stop.Token));
        Assert.NotNull(queued);
        queued();
        Assert.Empty(fake.Bound);
        Assert.Equal(new nint[] { 2 }, fake.Released);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InProgressBindingKeepsReferencesUntilUiRollback(bool closing)
    {
        using var stop = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var fake = new FakePanel
        {
            DuringBind = pointer =>
            {
                if (pointer != 2) return;
                entered.Set();
                if (!resume.Wait(5000)) throw new TimeoutException("测试未解除挂载阻塞");
            },
        };
        Task? callback = null;
        var binding = fake.Binding(action =>
        {
            callback = Task.Run(action);
            Assert.True(entered.Wait(5000));
            if (closing) stop.Cancel();
            return true;
        });
        try
        {
            // 强制回调已进入原生调用时，投递者先超时或收到关闭请求。
            if (closing) Assert.ThrowsAny<OperationCanceledException>(() => binding.Apply(2, 1, 5000, stop.Token));
            else Assert.Throws<TimeoutException>(() => binding.Apply(2, 1, 0, stop.Token));
            Assert.Equal(new nint[] { 2, 1 }, fake.Retained);
            Assert.Empty(fake.Released);
        }
        finally
        {
            resume.Set();
            if (callback is not null) await callback.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(new nint[] { 2, closing ? 0 : 1 }, fake.Bound);
        Assert.Equal(new nint[] { 1, 2 }, fake.Released);
        Assert.Empty(fake.Errors);
    }

    private sealed class FakePanel
    {
        public List<nint> Retained { get; } = [];
        public List<nint> Released { get; } = [];
        public List<nint> Bound { get; } = [];
        public List<Exception> Errors { get; } = [];
        public Action<nint>? DuringBind { get; set; }

        public SwapChainUiBinding Binding(Func<Action, bool> enqueue) =>
            new(enqueue, pointer =>
            {
                Bound.Add(pointer);
                DuringBind?.Invoke(pointer);
            }, Retained.Add, Released.Add, Errors.Add);
    }
}
