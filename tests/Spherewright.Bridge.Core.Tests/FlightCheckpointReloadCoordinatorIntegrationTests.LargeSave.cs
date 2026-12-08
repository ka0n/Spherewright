using System.IO.Pipes;
using Spherewright.Bridge.Core.Abstractions;
using Spherewright.Bridge.Core.Framing;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Transport;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class FlightCheckpointReloadCoordinatorIntegrationTests
{
    private static readonly TimeSpan ReloadTimeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task KnownCheckpointUsesOneHeldFileForDispatchAndPreservesTheOriginalKey(bool large, bool nativeThrows)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        if (large) fixture.SetSyntheticCheckpointEvidence(65L << 20);
        using var dispatcher = new BoundedMainThreadDispatcher(8);

        var hashes = 0;
        var coordinator = fixture.NewAsyncCoordinator(() => Interlocked.Increment(ref hashes));
        var prepared = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        Assert.Equal(1, hashes);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        var commit = fixture.CommitRequest(prepared.Value!);
        DSPGame.BeforeLoad = () =>
        {
            var lease = Assert.IsType<OwnedSaveRecoveryLease>(fixture.Sessions.SourceLease);
            Assert.Equal(fixture.Ticket.CheckpointFileFingerprint, lease.Fingerprint);
            Assert.Equal(new FileInfo(fixture.CheckpointPath).Length, lease.Prefix.FileLength);
            Assert.True(lease.MatchesEmbeddedIdentity(fixture.Ticket.OwnedSaveName));
            Assert.True(fixture.ReadDurableTicket().ReloadPending);
            Assert.Throws<IOException>(() => File.OpenWrite(fixture.CheckpointPath).Dispose());
            Assert.Throws<IOException>(() => Directory.Move(GameSave.Root, GameSave.Root + "-moved"));
            if (nativeThrows) throw new IOException("Synthetic interruption after native entry.");
        };

        var committed = await Pump(dispatcher, coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, CancellationToken.None));
        Assert.True(committed.Success, committed.Error?.Message);
        Assert.True(committed.Value!.Accepted);
        Assert.Equal(nativeThrows ? NormalActionStates.OutcomeUnknown : NormalActionStates.WaitingForGame, committed.Value.State);
        Assert.Equal(2, hashes);
        Assert.Equal(1, DSPGame.DispatchCalls);
        Assert.Throws<IOException>(() => File.OpenWrite(fixture.CheckpointPath).Dispose());
        var replay = await Pump(dispatcher, coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, CancellationToken.None));
        Assert.True(replay.Value!.IdempotentReplay);
        Assert.Equal(committed.Value.ActionId, replay.Value.ActionId);
        Assert.Equal(2, hashes);
        Assert.Equal(1, DSPGame.DispatchCalls);

        fixture.AdoptExactCheckpoint();
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.True(coordinator.TryGetActionResultOnMainThread(committed.Value.ActionId, out var terminal));
        Assert.True(terminal!.Succeeded);
    }

    [Theory]
    [InlineData("retired")]
    [InlineData("primary")]
    [InlineData("late-primary")]
    [InlineData("session")]
    [InlineData("revision")]
    [InlineData("observed-world-generation")]
    [InlineData("ticket")]
    [InlineData("expiry")]
    [InlineData("rejected-handoff")]
    [InlineData("save-root")]
    public async Task BackgroundCommitRechecksCurrentContextAndReleasesWithoutDispatch(string change)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        using var unblock = new ManualResetEventSlim(initialState: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var coordinator = fixture.NewAsyncCoordinator(() =>
        {
            if (!hold) return;
            entered.SetResult();
            Assert.True(unblock.Wait(ReloadTimeout));
        }, planLifetimeSeconds: change == "expiry" ? 2 : 60);

        var prepared = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        hold = true;
        unblock.Reset();
        var pending = coordinator.CommitAsync(dispatcher, fixture.CommitRequest(prepared.Value!), ReloadTimeout, CancellationToken.None);
        try
        {
            Assert.Equal(1, dispatcher.Pump(1, TimeSpan.FromSeconds(1)));
            await entered.Task.WaitAsync(ReloadTimeout);
            Assert.False(pending.IsCompleted);

            // The same dispatcher can finish a separate callback while the hash thread holds the file.
            Assert.True(dispatcher.TryEnqueue(() => 123, out var heartbeat));
            Assert.Equal(1, dispatcher.Pump(1, TimeSpan.FromSeconds(1)));
            Assert.Equal(123, await heartbeat.WaitAsync(ReloadTimeout));
            Assert.Throws<IOException>(() => File.OpenWrite(fixture.CheckpointPath).Dispose());
            switch (change)
            {
                case "save-root": GameSave.Root = fixture.CopyToChangedSaveRoot(); break;
                case "retired": fixture.Ticket.LifecycleState = FlightCheckpointLifecycleStates.Retired; break;
                case "primary": fixture.CoverCheckpointWithNewerPrimary(); break;
                case "late-primary": fixture.NormalActions.BeforeCanReload = fixture.CoverCheckpointWithNewerPrimary; break;
                case "session": fixture.Sessions.Snapshot.SessionId = "synthetic-other-session"; break;
                case "revision": fixture.Sessions.Snapshot.Revision++; break;
                case "observed-world-generation": fixture.Sessions.CheckpointVerificationGeneration++; break;
                case "ticket": fixture.Ticket.ExpiresAtUtc = fixture.Ticket.ExpiresAtUtc.AddHours(1); break;
                case "expiry":
                    var delay = prepared.Value!.ExpiresAtUtc - DateTimeOffset.UtcNow;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay + TimeSpan.FromMilliseconds(20));
                    break;
                case "rejected-handoff":
                    fixture.Sessions.ExpectNextSessionToBeLoadedFromFlightCheckpoint(fixture.Ticket,
                        OwnedSaveRecoveryLease.Open(GameSave.SavePath(fixture.Ticket.OwnedSaveName), fixture.Ticket.OwnedSaveName));
                    break;
            }
        }
        finally { unblock.Set(); }

        var rejected = await Pump(dispatcher, pending);
        if (change == "save-root")
        {
            var fresh = await Pump(dispatcher, coordinator.PrepareAsync(
                dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
            Assert.Equal(BridgeErrorCodes.StaleState, fresh.Error!.Code);
            GameSave.Root = Path.GetDirectoryName(GameSave.Root)!;
        }
        Assert.False(rejected.Success);
        Assert.Equal(change == "expiry" ? BridgeErrorCodes.PlanExpired
            : change == "rejected-handoff" ? BridgeErrorCodes.ActionFailed : BridgeErrorCodes.StaleState, rejected.Error!.Code);
        Assert.Equal(0, DSPGame.DispatchCalls);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        if (change is "primary" or "late-primary")
            Assert.Equal(FlightCheckpointLifecycleStates.Retired, fixture.ReadDurableTicket().LifecycleState);
        if (change == "rejected-handoff")
        {
            Assert.NotNull(fixture.Sessions.SourceLease);
            fixture.Sessions.CancelExpectedFlightCheckpointSession();
        }
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledOrTimedOutBackgroundVerificationNeverDispatches(bool expire)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        using var stop = new CancellationTokenSource();
        using var unblock = new ManualResetEventSlim(initialState: true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var coordinator = fixture.NewAsyncCoordinator(() =>
        {
            if (!hold) return;
            entered.SetResult();
            Assert.True(unblock.Wait(ReloadTimeout));
        });
        var prepared = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        var commit = fixture.CommitRequest(prepared.Value!);
        hold = true;
        unblock.Reset();
        var pending = coordinator.CommitAsync(dispatcher, commit,
            expire ? TimeSpan.FromSeconds(2) : ReloadTimeout, stop.Token);
        try
        {
            dispatcher.Pump(1, TimeSpan.FromSeconds(1));
            await entered.Task.WaitAsync(ReloadTimeout);
            if (expire)
                Assert.Equal(BridgeErrorCodes.RequestTimeout, (await pending.WaitAsync(ReloadTimeout)).Error!.Code);
            else
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(ReloadTimeout));
            }
            Assert.Throws<IOException>(() => File.OpenWrite(fixture.CheckpointPath).Dispose());
            Assert.Equal(0, DSPGame.DispatchCalls);
        }
        finally { unblock.Set(); }

        using var wait = new CancellationTokenSource(ReloadTimeout);
        while (true)
        {
            try
            {
                using var reopened = File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) { await Task.Delay(10, wait.Token); }
        }
        hold = false;
        GameCallResult<FlightCheckpointReloadResult> retry;
        do
        {
            retry = await Pump(dispatcher, coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, CancellationToken.None));
            if (retry.Error?.Code == BridgeErrorCodes.ServerBusy) await Task.Delay(1, wait.Token);
        }
        while (retry.Error?.Code == BridgeErrorCodes.ServerBusy);
        Assert.True(retry.Value!.Accepted);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Theory]
    [InlineData("non-peaceful")]
    [InlineData("different-version")]
    [InlineData("voyager")]
    [InlineData("historical-name")]
    [InlineData("invalid-fingerprint")]
    public async Task ProofDoesNotWeakenExistingPolicyOrExpandUnsupportedPaths(string variant)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        var hashes = 0;
        var coordinator = fixture.NewAsyncCoordinator(() => Interlocked.Increment(ref hashes));
        fixture.SetSyntheticCheckpointEvidence(65L << 20, variant);
        var result = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.False(result.Success);
        Assert.Equal(variant is "non-peaceful" or "different-version" ? 1 : 0, hashes);
        Assert.Equal(0, DSPGame.DispatchCalls);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public async Task CancellationWhileDispatchIsQueuedDiscardsTheProofAndCannotDispatchLater()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        using var stop = new CancellationTokenSource();
        var prepared = await Pump(dispatcher, fixture.Coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        var commit = fixture.CommitRequest(prepared.Value!);
        var queued = fixture.Coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, stop.Token);
        Assert.Equal(1, dispatcher.Pump(1, TimeSpan.FromSeconds(1)));

        using var wait = new CancellationTokenSource(ReloadTimeout);
        while (dispatcher.Count == 0) await Task.Delay(1, wait.Token);
        Assert.Throws<IOException>(() => File.OpenWrite(fixture.CheckpointPath).Dispose());
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(ReloadTimeout));
        dispatcher.Pump(8, TimeSpan.FromSeconds(1));
        Assert.Equal(0, DSPGame.DispatchCalls);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        var original = await Pump(dispatcher, fixture.Coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, CancellationToken.None));
        Assert.True(original.Value!.Accepted);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Fact]
    public async Task APreparedPlanCannotCrossSessionGenerations()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        var prepared = await Pump(dispatcher, fixture.Coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        fixture.Sessions.CheckpointVerificationGeneration++;
        var result = await Pump(dispatcher, fixture.Coordinator.CommitAsync(
            dispatcher, fixture.CommitRequest(prepared.Value!), ReloadTimeout, CancellationToken.None));
        Assert.Equal(BridgeErrorCodes.StaleState, result.Error!.Code);
        Assert.Equal(0, DSPGame.DispatchCalls);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedSaveRootRequiresReinitializationEvenWithAnOutstandingVerifiedLease(bool holdLease)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        var originalPath = fixture.CheckpointPath;
        var copyRoot = fixture.CopyToChangedSaveRoot();
        var hashes = 0;
        var coordinator = fixture.NewAsyncCoordinator(() => Interlocked.Increment(ref hashes));
        var prepared = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        var commit = fixture.CommitRequest(prepared.Value!);
        Task<GameCallResult<FlightCheckpointReloadResult>> pending;
        if (holdLease)
        {
            pending = coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, CancellationToken.None);
            Assert.Equal(1, dispatcher.Pump(1, TimeSpan.FromSeconds(1)));
            using var wait = new CancellationTokenSource(ReloadTimeout);
            while (dispatcher.Count == 0) await Task.Delay(1, wait.Token);
            Assert.Throws<IOException>(() => File.OpenWrite(originalPath).Dispose());
            GameSave.Root = copyRoot;
        }
        else
        {
            GameSave.Root = copyRoot;
            pending = coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, CancellationToken.None);
        }

        Assert.Equal(BridgeErrorCodes.StaleState, (await Pump(dispatcher, pending)).Error!.Code);
        var refused = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.Equal(BridgeErrorCodes.StaleState, refused.Error!.Code);
        Assert.Contains("reinitialize the shared checkpoint store and verifier", refused.Error.Recovery);
        Assert.Contains("Plugin host restart", refused.Error.Recovery);
        Assert.Equal(holdLease ? 2 : 1, hashes);
        Assert.Equal(0, DSPGame.DispatchCalls);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        using (File.Open(originalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        var reinitialized = fixture.NewAsyncCoordinator(() => Interlocked.Increment(ref hashes), store: fixture.ReopenStore());
        Assert.True((await Pump(dispatcher, reinitialized.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None))).Success);
    }

    [Fact]
    public async Task CancellationAfterPlanConsumptionPreventsLeaseAcceptance()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        using var stop = new CancellationTokenSource();
        var prepared = await Pump(dispatcher, fixture.Coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        var commit = fixture.CommitRequest(prepared.Value!);
        var finalEntered = false;
        fixture.NormalActions.BeforeCanReload = () =>
        {
            finalEntered = true;
            stop.Cancel();
        };

        var pending = fixture.Coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, stop.Token);
        try { Assert.False((await Pump(dispatcher, pending)).Success); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        fixture.NormalActions.BeforeCanReload = null;
        Assert.True(finalEntered);
        Assert.Null(fixture.Sessions.SourceLease);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(0, DSPGame.DispatchCalls);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.Equal(BridgeErrorCodes.PlanNotFound, (await Pump(dispatcher, fixture.Coordinator.CommitAsync(
            dispatcher, commit, ReloadTimeout, CancellationToken.None))).Error!.Code);
    }

    [Fact]
    public async Task TimeoutAfterNativeEntryRetainsOriginalActionAndPendingEvidence()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        using var releaseNative = new ManualResetEventSlim();
        var nativeEntered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        DSPGame.BeforeLoad = () =>
        {
            nativeEntered.SetResult(fixture.ReadDurableTicket().ReloadActionId!);
            Assert.True(releaseNative.Wait(ReloadTimeout));
        };
        var prepared = await Pump(dispatcher, fixture.Coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        var commit = fixture.CommitRequest(prepared.Value!);
        var pending = fixture.Coordinator.CommitAsync(dispatcher, commit, TimeSpan.FromSeconds(4), CancellationToken.None);
        var gameThread = Task.Run(() => Pump(dispatcher, nativeEntered.Task));
        string originalActionId;
        try
        {
            originalActionId = await nativeEntered.Task.WaitAsync(ReloadTimeout);
            Assert.Equal(BridgeErrorCodes.RequestTimeout, (await pending.WaitAsync(ReloadTimeout)).Error!.Code);
            Assert.True(fixture.ReadDurableTicket().ReloadPending);
            Assert.Throws<IOException>(() => File.OpenWrite(fixture.CheckpointPath).Dispose());
        }
        finally { releaseNative.Set(); }
        await gameThread.WaitAsync(ReloadTimeout);
        var replay = await Pump(dispatcher, fixture.Coordinator.CommitAsync(
            dispatcher, commit, ReloadTimeout, CancellationToken.None));
        Assert.True(replay.Value!.IdempotentReplay);
        Assert.Equal(originalActionId, replay.Value.ActionId);
        Assert.True(fixture.Coordinator.TryGetActionResultOnMainThread(originalActionId, out var waiting));
        Assert.Equal(commit.IdempotencyKey, waiting!.IdempotencyKey);
        Assert.False(waiting.Terminal);
        Assert.Equal(1, DSPGame.DispatchCalls);
        fixture.AdoptExactCheckpoint();
        Assert.True(fixture.Coordinator.TryGetActionResultOnMainThread(originalActionId, out var terminal));
        Assert.True(terminal!.Succeeded);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public async Task CancellationBeforeInitialDispatchSkipsHistoricalSynchronousRoutes()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        var coordinator = fixture.NewAsyncCoordinator(() => throw new InvalidOperationException("Historical route used the worker."));
        fixture.SetSyntheticCheckpointEvidence(4096, "historical-name");
        using var cancelled = new CancellationTokenSource();
        var queuedPrepare = coordinator.PrepareAsync(dispatcher, fixture.PrepareRequest(), ReloadTimeout, cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pump(dispatcher, queuedPrepare));
        dispatcher.Pump(8, TimeSpan.FromSeconds(1));

        var prepared = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, CancellationToken.None));
        Assert.True(prepared.Success, prepared.Error?.Message);
        var commit = fixture.CommitRequest(prepared.Value!);
        using var cancelCommit = new CancellationTokenSource();
        var queuedCommit = coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, cancelCommit.Token);
        cancelCommit.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pump(dispatcher, queuedCommit));
        dispatcher.Pump(8, TimeSpan.FromSeconds(1));
        Assert.Equal(0, DSPGame.DispatchCalls);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        Assert.True((await Pump(dispatcher, coordinator.CommitAsync(
            dispatcher, commit, ReloadTimeout, CancellationToken.None))).Value!.Accepted);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Fact]
    public async Task BrokenPipeDuringVerificationStillRequiresOriginalKeyReconciliation()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        using var dispatcher = new BoundedMainThreadDispatcher(8);
        using var serverLifetime = new CancellationTokenSource(ReloadTimeout);
        using var releaseHash = new ManualResetEventSlim(initialState: true);
        var hashEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = false;
        var coordinator = fixture.NewAsyncCoordinator(() =>
        {
            if (!hold) return;
            hashEntered.SetResult();
            Assert.True(releaseHash.Wait(ReloadTimeout));
        });
        var prepared = await Pump(dispatcher, coordinator.PrepareAsync(
            dispatcher, fixture.PrepareRequest(), ReloadTimeout, serverLifetime.Token));
        Assert.True(prepared.Success, prepared.Error?.Message);
        var commit = fixture.CommitRequest(prepared.Value!);
        var pipeName = "spherewright-offline-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        var codec = new FrameCodec(8192);
        var connection = server.WaitForConnectionAsync(serverLifetime.Token);
        await client.ConnectAsync(serverLifetime.Token);
        await connection;
        var receiving = codec.ReadFrameAsync(server, serverLifetime.Token);
        await codec.WriteFrameAsync(client, FrameCodec.EncodeUtf8(PluginJson.Serialize(commit)), serverLifetime.Token);
        var frame = Assert.IsType<byte[]>(await receiving);
        var request = PluginJson.Deserialize<CommitFlightCheckpointReloadRequest>(FrameCodec.DecodeUtf8(frame))!;

        // Like the request loop, finish the active operation before reading or writing
        // another frame. Only host shutdown explicitly cancels coordinator dispatch.
        releaseHash.Reset();
        hold = true;
        var pending = coordinator.CommitAsync(dispatcher, request, ReloadTimeout, serverLifetime.Token);
        try
        {
            Assert.Equal(1, dispatcher.Pump(1, TimeSpan.FromSeconds(1)));
            await hashEntered.Task.WaitAsync(serverLifetime.Token);
            client.Dispose();
            Assert.False(pending.IsCompleted);
            Assert.Equal(0, DSPGame.DispatchCalls);
        }
        finally { releaseHash.Set(); }
        var original = Assert.IsType<FlightCheckpointReloadResult>((await Pump(dispatcher, pending)).Value);
        Assert.True(original.Accepted);
        await Assert.ThrowsAnyAsync<IOException>(() => codec.WriteFrameAsync(server,
            FrameCodec.EncodeUtf8(PluginJson.Serialize(original)), serverLifetime.Token));
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        var replay = await Pump(dispatcher, coordinator.CommitAsync(dispatcher, commit, ReloadTimeout, serverLifetime.Token));
        Assert.True(replay.Value!.IdempotentReplay);
        Assert.Equal(original.ActionId, replay.Value.ActionId);
        Assert.True(coordinator.TryGetActionResultOnMainThread(original.ActionId, out var waiting));
        Assert.Equal(commit.IdempotencyKey, waiting!.IdempotencyKey);
        Assert.Equal(1, DSPGame.DispatchCalls);
        fixture.AdoptExactCheckpoint();
        Assert.True(coordinator.TryGetActionResultOnMainThread(original.ActionId, out var terminal));
        Assert.True(terminal!.Succeeded);
        using (File.Open(fixture.CheckpointPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    private static async Task<T> Pump<T>(BoundedMainThreadDispatcher dispatcher, Task<T> task)
    {
        using var wait = new CancellationTokenSource(ReloadTimeout);
        while (!task.IsCompleted)
        {
            dispatcher.Pump(8, TimeSpan.FromSeconds(1));
            if (!task.IsCompleted) await Task.Delay(1, wait.Token);
        }
        return await task;
    }
}
