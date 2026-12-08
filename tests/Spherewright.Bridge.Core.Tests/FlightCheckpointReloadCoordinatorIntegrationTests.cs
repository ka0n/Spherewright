using BepInEx.Logging;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Transport;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

// Executes the linked production coordinator and store against synthetic save
// prefixes and native/session substitutes. This is NOT Unity, real-game recovery,
// an actual native dispatch, a normal-save acceptance or a Windows ACL proof.
[Collection("Owned resume native substitutes")]
public sealed partial class FlightCheckpointReloadCoordinatorIntegrationTests
{
    [Fact]
    public void OriginalActionAndKeyAndPendingAreRegisteredBeforeNativeEntry()
    {
        using var fixture = new Fixture();
        var request = fixture.CommitRequest(fixture.Prepare());
        FlightCheckpointReloadResult? replayInsideNativeEntry = null;
        DSPGame.BeforeLoad = () =>
        {
            var durable = fixture.ReadDurableTicket();
            Assert.True(durable.ReloadPending);
            Assert.False(string.IsNullOrWhiteSpace(durable.ReloadActionId));
            Assert.NotNull(fixture.Sessions.ExpectedFlightCheckpoint);
            Assert.NotNull(fixture.Sessions.SourceLease);
            Assert.True(fixture.Coordinator.TryGetActionResultOnMainThread(durable.ReloadActionId, out var original));
            Assert.Equal(request.IdempotencyKey, original!.IdempotencyKey);
            Assert.False(original.Terminal);
            var replay = fixture.Coordinator.CommitOnMainThread(request);
            Assert.True(replay.Success, replay.Error?.Message);
            replayInsideNativeEntry = replay.Value;
            Assert.True(replayInsideNativeEntry!.IdempotentReplay);
            Assert.Equal(durable.ReloadActionId, replayInsideNativeEntry.ActionId);
        };

        var accepted = fixture.CommitAccepted(request);

        Assert.Equal(NormalActionStates.WaitingForGame, accepted.State);
        Assert.NotNull(replayInsideNativeEntry);
        Assert.Equal(accepted.ActionId, replayInsideNativeEntry!.ActionId);
        Assert.Equal(1, DSPGame.DispatchCalls);
        Assert.Equal(1, DSPGame.LoadCalls);
        Assert.Equal(fixture.Ticket.CheckpointSaveName, DSPGame.LoadedName);
        Assert.Equal(1, fixture.NormalActions.ReloadStartingCalls);
    }

    [Fact]
    public void PendingReloadRejectsRekeyingSecondPreparedTokenAndFreshPrepare()
    {
        using var fixture = new Fixture();
        var first = fixture.CommitRequest(fixture.Prepare());
        var second = fixture.CommitRequest(fixture.Prepare());
        var accepted = fixture.CommitAccepted(first);

        var sameKey = fixture.Coordinator.CommitOnMainThread(first);
        Assert.True(sameKey.Success);
        Assert.True(sameKey.Value!.IdempotentReplay);
        Assert.Equal(accepted.ActionId, sameKey.Value.ActionId);
        var rekeyed = fixture.Coordinator.CommitOnMainThread(new()
        {
            PlanToken = first.PlanToken, IdempotencyKey = Guid.NewGuid().ToString("D"),
        });
        Assert.False(rekeyed.Success);
        Assert.Equal(BridgeErrorCodes.PlanNotFound, rekeyed.Error!.Code);
        var alreadyPrepared = fixture.Coordinator.CommitOnMainThread(second);
        Assert.False(alreadyPrepared.Success);
        Assert.Equal(BridgeErrorCodes.StaleState, alreadyPrepared.Error!.Code);
        Assert.False(fixture.Coordinator.PrepareOnMainThread(fixture.PrepareRequest()).Success);
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        Assert.False(fixture.Store.TryMarkAttemptStarted(fixture.Ticket.CheckpointId, "synthetic-new-flight", 130, out _));
        Assert.False(fixture.Store.TryMarkRecoveryRequired(fixture.Ticket.CheckpointId, "synthetic-original-flight", 130, out _));
        Assert.False(fixture.Store.TryMarkFlightSucceeded(fixture.Ticket.CheckpointId, "synthetic-original-flight", 130, out _));
        Assert.Equal(FlightCheckpointLifecycleStates.RecoveryRequired, fixture.Ticket.LifecycleState);
        Assert.Equal(accepted.ActionId, fixture.ReadDurableTicket().ReloadActionId);
        Assert.Equal(1, DSPGame.DispatchCalls);
        Assert.Equal(1, DSPGame.LoadCalls);
    }

    [Fact]
    public void NativeEntryThrowPreservesOriginalActionKeyLeaseExpectationAndDurablePending()
    {
        using var fixture = new Fixture();
        var request = fixture.CommitRequest(fixture.Prepare());
        DSPGame.BeforeLoad = () => throw new IOException("Synthetic failure after native entry.");

        var accepted = fixture.CommitAccepted(request);

        Assert.Equal(NormalActionStates.OutcomeUnknown, accepted.State);
        Assert.Equal(1, DSPGame.DispatchCalls);
        Assert.Equal(0, DSPGame.LoadCalls); // The substitute entered but did not finish.
        Assert.NotNull(fixture.Sessions.SourceLease);
        Assert.NotNull(fixture.Sessions.ExpectedFlightCheckpoint);
        Assert.Equal(0, fixture.Sessions.FlightExpectationCancellationCalls);
        var durable = fixture.ReadDurableTicket();
        Assert.True(durable.ReloadPending);
        Assert.Equal(accepted.ActionId, durable.ReloadActionId);
        Assert.Equal(WriteHealthStates.Quarantined, fixture.Sessions.Snapshot.WriteHealth);
        Assert.Equal(accepted.ActionId, fixture.Sessions.Snapshot.WriteQuarantineActionId);
        var original = fixture.ReadAction(accepted.ActionId);
        Assert.Equal(accepted.ActionId, original.ActionId);
        Assert.Equal(request.IdempotencyKey, original.IdempotencyKey);
        Assert.Equal(NormalActionStates.OutcomeUnknown, original.State);
        Assert.False(original.Terminal);
        Assert.False(original.Succeeded);
        var replay = fixture.Coordinator.CommitOnMainThread(request);
        Assert.True(replay.Success);
        Assert.True(replay.Value!.IdempotentReplay);
        Assert.Equal(accepted.ActionId, replay.Value.ActionId);
        Assert.Equal(NormalActionStates.OutcomeUnknown, replay.Value.State);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestartReadsDurablePendingAndCannotPrepareAnotherLoad(bool entryThrows)
    {
        using var fixture = new Fixture();
        var request = fixture.CommitRequest(fixture.Prepare());
        if (entryThrows) DSPGame.BeforeLoad = () => throw new IOException("Synthetic native entry failure.");
        var accepted = fixture.CommitAccepted(request);

        var reopened = fixture.ReopenStore();
        Assert.True(reopened.HasUnreconciledReload);
        var afterRestart = fixture.NewCoordinator(reopened);
        Assert.False(afterRestart.PrepareOnMainThread(fixture.PrepareRequest()).Success);
        Assert.False(afterRestart.TryGetActionResultOnMainThread(accepted.ActionId, out _));
        Assert.Equal(accepted.ActionId, fixture.ReadDurableTicket().ReloadActionId);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Fact]
    public void AlreadyCheckpointLoadedSourceSessionCannotPretendThrownLoadCompleted()
    {
        using var fixture = new Fixture();
        fixture.SetCheckpointSnapshot(Fixture.SourceSessionId);
        var request = fixture.CommitRequest(fixture.Prepare());
        DSPGame.BeforeLoad = () => throw new IOException("Synthetic entry failure with old checkpoint session still alive.");
        var accepted = fixture.CommitAccepted(request);

        var original = fixture.ReadAction(accepted.ActionId);

        Assert.Equal(NormalActionStates.OutcomeUnknown, original.State);
        Assert.False(original.Terminal);
        Assert.False(original.Succeeded);
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(0, fixture.Sessions.ClearQuarantineCalls);
        Assert.NotNull(fixture.Sessions.SourceLease);
    }

    [Fact]
    public void ExactNewSessionConvergesOriginalUnknownAndCompletedSnapshotStaysStable()
    {
        using var fixture = new Fixture();
        var request = fixture.CommitRequest(fixture.Prepare());
        DSPGame.BeforeLoad = () => throw new IOException("Synthetic entry failure before eventual exact adoption.");
        var accepted = fixture.CommitAccepted(request);
        fixture.AdoptExactCheckpoint();

        var completed = fixture.ReadAction(accepted.ActionId);

        Assert.Equal(NormalActionStates.Completed, completed.State);
        Assert.True(completed.Terminal);
        Assert.True(completed.Succeeded);
        Assert.True(completed.ReconciledFromOutcomeUnknown);
        Assert.Equal(request.IdempotencyKey, completed.IdempotencyKey);
        Assert.Equal(Fixture.AdoptedSessionId, completed.SessionId);
        Assert.Equal(fixture.Ticket.OriginPlanetId, completed.PlanetId);
        Assert.Equal(FlightCheckpointLifecycleStates.Recovered, fixture.ReadDurableTicket().LifecycleState);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(WriteHealthStates.Healthy, fixture.Sessions.Snapshot.WriteHealth);
        Assert.Null(fixture.Sessions.Snapshot.WriteQuarantineActionId);
        Assert.Equal(1, fixture.Sessions.ClearQuarantineCalls);

        fixture.Sessions.Snapshot.OwnedBySpherewright = false;
        fixture.Sessions.Snapshot.GameLoaded = false;
        fixture.Sessions.Snapshot.SessionId = "synthetic-later-unrelated-session";
        fixture.Sessions.Snapshot.FlightCheckpointId = "synthetic-other-checkpoint";
        fixture.Sessions.Snapshot.LocalPlanetId = 999;
        fixture.Sessions.Snapshot.GameTick = 9999;
        fixture.Sessions.FlightCheckpointAdoptionError = "Synthetic later error cannot rewrite accepted completion.";
        var later = fixture.ReadAction(accepted.ActionId);
        Assert.Same(completed, later);
        Assert.Equal(Fixture.AdoptedSessionId, later.SessionId);
        Assert.Equal(NormalActionStates.Completed, later.State);
        Assert.True(later.Succeeded);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Theory]
    [InlineData("same-session")]
    [InlineData("no-session")]
    [InlineData("not-owned")]
    [InlineData("wrong-owned-save")]
    [InlineData("not-loaded")]
    [InlineData("wrong-checkpoint")]
    [InlineData("wrong-origin")]
    [InlineData("older-tick")]
    [InlineData("not-from-checkpoint")]
    public void AdoptionMustProveEveryExactNewSessionBinding(string fault)
    {
        using var fixture = new Fixture();
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        fixture.AdoptExactCheckpoint();
        var snapshot = fixture.Sessions.Snapshot;
        switch (fault)
        {
            case "same-session": snapshot.SessionId = Fixture.SourceSessionId; break;
            case "no-session": snapshot.SessionId = null; break;
            case "not-owned": snapshot.OwnedBySpherewright = false; break;
            case "wrong-owned-save": snapshot.SaveName = "synthetic-different-owned-primary"; break;
            case "not-loaded": snapshot.GameLoaded = false; break;
            case "wrong-checkpoint": snapshot.FlightCheckpointId = "synthetic-other-checkpoint"; break;
            case "wrong-origin": snapshot.LocalPlanetId = fixture.Ticket.DestinationPlanetId; break;
            case "older-tick": snapshot.GameTick = fixture.Ticket.SavedGameTick - 1; break;
            case "not-from-checkpoint": snapshot.CurrentSessionLoadedFromFlightCheckpoint = false; break;
        }

        var original = fixture.ReadAction(accepted.ActionId);

        Assert.False(original.Terminal);
        Assert.False(original.Succeeded);
        Assert.NotEqual(NormalActionStates.Completed, original.State);
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Fact]
    public void DifferentReloadMarkerCannotBeClearedByTheOriginalAction()
    {
        using var fixture = new Fixture();
        DSPGame.BeforeLoad = () => throw new IOException("Synthetic unknown load.");
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        fixture.Ticket.ReloadActionId = "synthetic-different-reload-action";
        fixture.AdoptExactCheckpoint();

        var original = fixture.ReadAction(accepted.ActionId);

        Assert.Equal(NormalActionStates.OutcomeUnknown, original.State);
        Assert.False(original.Terminal);
        Assert.True(fixture.Store.HasUnreconciledReload);
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(accepted.ActionId, fixture.Sessions.Snapshot.WriteQuarantineActionId);
        Assert.Equal(0, fixture.Sessions.ClearQuarantineCalls);
        Assert.False(fixture.Store.TryMarkReloadReconciled(fixture.Ticket.CheckpointId, accepted.ActionId, out _));
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Fact]
    public void StaleActionCannotReconcileTheDurableOriginalMarker()
    {
        using var fixture = new Fixture();
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        Assert.False(fixture.Store.TryMarkReloadReconciled(fixture.Ticket.CheckpointId, "synthetic-stale-action", out _));
        var durable = fixture.ReadDurableTicket();
        Assert.True(durable.ReloadPending);
        Assert.Equal(accepted.ActionId, durable.ReloadActionId);
    }

    [Fact]
    public void ExactAdoptionDoesNotClearAnotherActionsQuarantine()
    {
        using var fixture = new Fixture();
        DSPGame.BeforeLoad = () => throw new IOException("Synthetic unknown load.");
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        fixture.Sessions.Snapshot.WriteQuarantineActionId = "synthetic-unrelated-action";
        fixture.AdoptExactCheckpoint();

        var completed = fixture.ReadAction(accepted.ActionId);

        Assert.True(completed.Succeeded);
        Assert.Equal(WriteHealthStates.Quarantined, fixture.Sessions.Snapshot.WriteHealth);
        Assert.Equal("synthetic-unrelated-action", fixture.Sessions.Snapshot.WriteQuarantineActionId);
        Assert.Equal(0, fixture.Sessions.ClearQuarantineCalls);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
    }

    [Fact]
    public void FinalStrongFileCheckRejectsSameHeaderBodyReplacementBeforeAnyNativeEntry()
    {
        using var fixture = new Fixture();
        var request = fixture.CommitRequest(fixture.Prepare());
        fixture.NormalActions.BeforeCanReload = fixture.ReplaceCheckpointBodyKeepingHeaderAndTimestamp;

        var rejected = fixture.Coordinator.CommitOnMainThread(request);

        Assert.False(rejected.Success);
        Assert.Equal(BridgeErrorCodes.ActionFailed, rejected.Error!.Code);
        Assert.Equal(0, DSPGame.DispatchCalls);
        Assert.Equal(0, DSPGame.LoadCalls);
        Assert.Equal(0, fixture.NormalActions.ReloadStartingCalls);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        Assert.Null(fixture.Sessions.SourceLease);
        Assert.Null(fixture.Sessions.ExpectedFlightCheckpoint);
    }

    [Fact]
    public void PendingPersistenceFailureFailsOriginalActionWithoutEnteringNativeLoad()
    {
        using var fixture = new Fixture();
        var request = fixture.CommitRequest(fixture.Prepare());
        fixture.FailSecureWrites();

        var reply = fixture.Coordinator.CommitOnMainThread(request);

        Assert.True(reply.Success, reply.Error?.Message);
        Assert.False(reply.Value!.Accepted);
        Assert.Equal(NormalActionStates.ActionFailed, reply.Value.State);
        Assert.Equal(0, DSPGame.DispatchCalls);
        Assert.Equal(0, DSPGame.LoadCalls);
        Assert.Null(fixture.Sessions.SourceLease);
        Assert.Null(fixture.Sessions.ExpectedFlightCheckpoint);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        var original = fixture.ReadAction(reply.Value.ActionId);
        Assert.Equal(NormalActionStates.ActionFailed, original.State);
        Assert.True(original.Terminal);
        Assert.False(original.Succeeded);
        var replay = fixture.Coordinator.CommitOnMainThread(request);
        Assert.True(replay.Success);
        Assert.True(replay.Value!.IdempotentReplay);
        Assert.False(replay.Value.Accepted);
        Assert.Equal(reply.Value.ActionId, replay.Value.ActionId);
        Assert.Equal(0, DSPGame.DispatchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReconciliationPersistenceFailureKeepsOriginalUnknownUntilDurableClosure(bool entryThrows)
    {
        using var fixture = new Fixture();
        if (entryThrows) DSPGame.BeforeLoad = () => throw new IOException("Synthetic unknown load.");
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        fixture.AdoptExactCheckpoint();
        fixture.FailSecureWrites();
        var pending = fixture.ReadAction(accepted.ActionId);
        Assert.Equal(NormalActionStates.OutcomeUnknown, pending.State);
        Assert.False(pending.Terminal);
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(0, fixture.Sessions.ClearQuarantineCalls);

        fixture.AllowSecureWrites();
        var completed = fixture.ReadAction(accepted.ActionId);
        Assert.True(completed.Succeeded);
        Assert.True(completed.ReconciledFromOutcomeUnknown);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(WriteHealthStates.Healthy, fixture.Sessions.Snapshot.WriteHealth);
        Assert.Null(fixture.Sessions.Snapshot.WriteQuarantineActionId);
        Assert.Equal(1, fixture.Sessions.ClearQuarantineCalls);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Fact]
    public void RecoveredCheckpointCannotReloadAgainWithoutANewFailedFlight()
    {
        using var fixture = new Fixture();
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        fixture.AdoptExactCheckpoint();
        Assert.True(fixture.ReadAction(accepted.ActionId).Succeeded);
        Assert.Equal(FlightCheckpointLifecycleStates.Recovered, fixture.ReadDurableTicket().LifecycleState);
        Assert.False(fixture.Coordinator.PrepareOnMainThread(fixture.PrepareRequest()).Success);
        Assert.False(fixture.NewCoordinator(fixture.ReopenStore()).PrepareOnMainThread(fixture.PrepareRequest()).Success);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AdoptionErrorNeverRemovesTheDurablePendingBarrierOrPermitsRekeying(bool entryThrows)
    {
        using var fixture = new Fixture();
        if (entryThrows) DSPGame.BeforeLoad = () => throw new IOException("Synthetic unknown native load.");
        var accepted = fixture.CommitAccepted(fixture.CommitRequest(fixture.Prepare()));
        fixture.Sessions.FlightCheckpointAdoptionError = "Synthetic protected adoption wait expired; no verified native rejection.";
        var pending = fixture.ReadAction(accepted.ActionId);
        Assert.Equal(NormalActionStates.OutcomeUnknown, pending.State);
        Assert.False(pending.Terminal);
        Assert.False(pending.Succeeded);
        Assert.Equal(WriteHealthStates.Quarantined, fixture.Sessions.Snapshot.WriteHealth);
        Assert.Equal(accepted.ActionId, fixture.Sessions.Snapshot.WriteQuarantineActionId);
        Assert.True(fixture.ReadDurableTicket().ReloadPending);
        Assert.False(fixture.Coordinator.PrepareOnMainThread(fixture.PrepareRequest()).Success);
        Assert.False(fixture.NewCoordinator(fixture.ReopenStore()).PrepareOnMainThread(fixture.PrepareRequest()).Success);
        Assert.Equal(1, DSPGame.DispatchCalls);
        fixture.AdoptExactCheckpoint();
        var completed = fixture.ReadAction(accepted.ActionId);
        Assert.True(completed.Succeeded);
        Assert.True(completed.Terminal);
        Assert.True(completed.ReconciledFromOutcomeUnknown);
        Assert.False(fixture.ReadDurableTicket().ReloadPending);
        Assert.Equal(WriteHealthStates.Healthy, fixture.Sessions.Snapshot.WriteHealth);
        Assert.Equal(1, fixture.Sessions.ClearQuarantineCalls);
        Assert.Equal(1, DSPGame.DispatchCalls);
    }

    [Theory]
    [InlineData("adopt")]
    [InlineData("reject")]
    [InlineData("handoff-failure")]
    public async Task TrackerLeaseOwnsWorkerFileAncestorsAndReservation(string outcome)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture(nativeWorldIdentity: true);
        var ticket = fixture.Ticket;
        var path = GameSave.SavePath(ticket.CheckpointSaveName);
        var root = Path.GetDirectoryName(path)!;
        var slot = Path.GetFileName(path);
        var worker = new LargeSaveVerificationWorker(root, slot);
        using var stop = new CancellationTokenSource();
        using var request = Start();
        await request.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        using var lease = Assert.IsType<OwnedSaveRecoveryLease>(request.Take(prefix => prefix.Peaceful));
        using var primary = OwnedSaveRecoveryLease.Open(GameSave.SavePath(ticket.OwnedSaveName), ticket.OwnedSaveName);
        Assert.True(lease.HasSameNativeWorldIdentity(primary));
        Assert.True(lease.MatchesEmbeddedIdentity(ticket.OwnedSaveName));
        Assert.Equal(ticket.CheckpointFileFingerprint, lease.Fingerprint);
        Assert.Equal(File.GetLastWriteTimeUtc(path), lease.WrittenAtUtc.UtcDateTime);
        Assert.Equal("sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))
            .ToLowerInvariant(), lease.ContentFingerprint);

        if (outcome == "handoff-failure")
        {
            fixture.Sessions.ExpectNextSessionToBeLoadedFromFlightCheckpoint(ticket, primary);
            try
            {
                Assert.Throws<InvalidOperationException>(() =>
                    fixture.Sessions.ExpectNextSessionToBeLoadedFromFlightCheckpoint(ticket, lease));
            }
            finally
            {
                lease.Dispose();
            }
            Assert.Same(primary, fixture.Sessions.SourceLease);
            fixture.Sessions.CancelExpectedFlightCheckpointSession();
        }
        else
        {
            fixture.Sessions.ExpectNextSessionToBeLoadedFromFlightCheckpoint(ticket, lease);
            Assert.Same(lease, fixture.Sessions.SourceLease);
            stop.Cancel();
            request.Dispose();
            Assert.False(request.Released.IsCompleted);
            Assert.Throws<IOException>(() => File.OpenWrite(path).Dispose());
            Assert.Throws<IOException>(() => Directory.Move(root, root + "-moved"));
            if (outcome == "adopt") fixture.AdoptExactCheckpoint();
            else fixture.Sessions.CancelExpectedFlightCheckpointSession();
        }

        lease.Dispose();
        await request.Released.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(fixture.Sessions.SourceLease);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        using var next = Start();
        await next.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        using var pending = Start();
        await pending.Completion.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(worker.TryStart(slot, ticket.OwnedSaveName, ticket.SavedGameTick,
            ticket.CheckpointFileFingerprint, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));

        LargeSaveVerificationWorker.Request Start() => Assert.IsType<LargeSaveVerificationWorker.Request>(
            worker.TryStart(slot, ticket.OwnedSaveName, ticket.SavedGameTick, ticket.CheckpointFileFingerprint,
                stop.IsCancellationRequested ? CancellationToken.None : stop.Token, LargeSaveVerificationWorker.MaximumAge));
    }

    private sealed class Fixture : IDisposable
    {
        internal const string SourceSessionId = "synthetic-flight-source-session";
        internal const string AdoptedSessionId = "synthetic-new-checkpoint-session";
        private const string Identity = "synthetic-flight-owned-primary";
        private const string Version = "0.10.35.29151";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "spherewright-checkpoint-reload-" + Guid.NewGuid().ToString("N"));
        private readonly string _previousRoot = GameSave.Root;
        private readonly BridgeError? _previousReadiness = TestWorldCoordinator.ReadinessError;
        private readonly int _previousLoads = DSPGame.LoadCalls;
        private readonly int _previousDispatches = DSPGame.DispatchCalls;
        private readonly string? _previousLoadedName = DSPGame.LoadedName;
        private readonly Action? _previousBeforeLoad = DSPGame.BeforeLoad;
        internal GameSessionTracker Sessions { get; } = new();
        internal NormalGameActionCoordinator NormalActions { get; } = new();
        internal FlightCheckpointStore Store { get; }
        internal FlightCheckpointTicket Ticket { get; }
        internal FlightCheckpointReloadCoordinator Coordinator { get; }
        private string Handoff => Path.Combine(_root, "handoff");
        private string TicketPath => Path.Combine(Handoff, "flight-checkpoint.json");

        internal Fixture(bool nativeWorldIdentity = false)
        {
            Directory.CreateDirectory(_root);
            GameSave.Root = _root;
            TestWorldCoordinator.ReadinessError = null;
            DSPGame.LoadCalls = 0;
            DSPGame.DispatchCalls = 0;
            DSPGame.LoadedName = null;
            DSPGame.BeforeLoad = null;
            try
            {
                Store = ReopenStore();
                Ticket = Store.CreateDraft(Identity, SourceSessionId, 1, 101, 201, "synthetic-player", "synthetic-star");
                WriteSave(Ticket.OwnedSaveName, 90, nativeWorldIdentity);
                WriteSave(Ticket.CheckpointSaveName, 100, nativeWorldIdentity);
                Store.PersistCompletedCheckpoint(Ticket, 100);
                Assert.True(Store.TryMarkAttemptStarted(Ticket.CheckpointId, "synthetic-original-flight", 101, out _));
                Assert.True(Store.TryMarkRecoveryRequired(Ticket.CheckpointId, "synthetic-original-flight", 120, out _));
                Sessions.IsCurrentSessionOwned = true;
                Sessions.OwnedSaveName = Identity;
                Sessions.SessionId = SourceSessionId;
                Sessions.Snapshot.GameLoaded = true;
                Sessions.Snapshot.OwnedBySpherewright = true;
                Sessions.Snapshot.SessionId = SourceSessionId;
                Sessions.Snapshot.SaveName = Identity;
                Sessions.Snapshot.LocalPlanetId = Ticket.OriginPlanetId;
                Sessions.Snapshot.GameTick = 120;
                Sessions.Snapshot.GameVersion = Version;
                Sessions.Snapshot.WritesAllowed = true;
                NormalActions.FailedFlightCheckpointId = Ticket.CheckpointId;
                Coordinator = NewCoordinator(Store);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal string CheckpointPath => GameSave.SavePath(Ticket.CheckpointSaveName);
        internal void CoverCheckpointWithNewerPrimary() => WriteSave(Ticket.OwnedSaveName, Ticket.SavedGameTick + 1);

        internal string CopyToChangedSaveRoot()
        {
            var current = GameSave.Root;
            var changed = Path.Combine(_root, "changed-root");
            Directory.CreateDirectory(changed);
            foreach (var name in new[] { Ticket.OwnedSaveName, Ticket.CheckpointSaveName })
            {
                var oldPath = Path.Combine(current, name + ".dsv");
                var newPath = Path.Combine(changed, name + ".dsv");
                File.Copy(oldPath, newPath);
                File.SetLastWriteTimeUtc(newPath, File.GetLastWriteTimeUtc(oldPath));
            }
            return changed;
        }

        internal FlightCheckpointReloadCoordinator NewAsyncCoordinator(Action hashStarted, int planLifetimeSeconds = 60,
            FlightCheckpointStore? store = null) =>
            new(true, planLifetimeSeconds, 30, 32, Sessions, store ?? Store, NormalActions,
                root => new LargeSaveVerificationWorker(root, FlightCheckpointStore.GeneratedCheckpointPrefix, hashStarted));

        internal void SetSyntheticCheckpointEvidence(long length, string variant = "")
        {
            if (variant == "historical-name")
            {
                var oldPath = CheckpointPath;
                Ticket.CheckpointSaveName = FlightCheckpointStore.GeneratedCheckpointPrefix + "synthetic-historical";
                File.Move(oldPath, CheckpointPath);
            }

            using (var file = File.OpenWrite(CheckpointPath))
            using (var writer = new BinaryWriter(file))
            {
                file.SetLength(length);
                file.Position = 6;
                writer.Write(length);
                if (variant == "non-peaceful")
                {
                    file.Position = 19;
                    writer.Write(false);
                }
                if (variant == "different-version")
                {
                    file.Position = 32;
                    writer.Write(29145);
                }
                file.Position = length - 1;
                writer.Write((byte)81);
            }

            using var reader = File.OpenRead(CheckpointPath);
            var prefix = OwnedSavePrefixReader.Read(reader, Ticket.OwnedSaveName);
            reader.Position = 0;
            var sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(reader));
            var writeTime = new DateTimeOffset(File.GetLastWriteTimeUtc(CheckpointPath), TimeSpan.Zero);
            // The synthetic fixture supplies a previously trusted ticket. The production reload cannot mint this proof.
            Ticket.CheckpointFileFingerprint = variant == "invalid-fingerprint" ? "synthetic-unsupported"
                : CanonicalStateHash.Combine("verified-owned-last-exit-v1", prefix.FileLength, prefix.GameTick,
                    prefix.SavedAtUtc, prefix.GameVersion, prefix.Peaceful, prefix.Sandbox, prefix.MatchesExpectedIdentity,
                    prefix.PrefixEnd, writeTime, sha256);
            if (variant == "voyager") Ticket.VoyagerJourneyId = Guid.NewGuid().ToString("D");
            File.WriteAllText(TicketPath, PluginJson.Serialize(Ticket));
        }

        internal FlightCheckpointStore ReopenStore() => new("synthetic-bridge", Version, new ManualLogSource(), Handoff);
        internal FlightCheckpointReloadCoordinator NewCoordinator(FlightCheckpointStore store) =>
            new(true, 60, 30, 32, Sessions, store, NormalActions);
        internal PrepareFlightCheckpointReloadRequest PrepareRequest() => new() { ReloadToken = Ticket.ReloadToken };
        internal PreparedFlightCheckpointReloadPlan Prepare()
        {
            var prepared = Coordinator.PrepareOnMainThread(PrepareRequest());
            Assert.True(prepared.Success, prepared.Error?.Message);
            Assert.True(prepared.Value!.Prepared);
            Assert.True(prepared.Value.CommitAllowedNow);
            return prepared.Value;
        }
        internal CommitFlightCheckpointReloadRequest CommitRequest(PreparedFlightCheckpointReloadPlan plan) => new()
        {
            PlanToken = plan.PlanToken, IdempotencyKey = Guid.NewGuid().ToString("D"),
        };
        internal FlightCheckpointReloadResult CommitAccepted(CommitFlightCheckpointReloadRequest request)
        {
            var committed = Coordinator.CommitOnMainThread(request);
            Assert.True(committed.Success, committed.Error?.Message);
            Assert.True(committed.Value!.Accepted);
            return committed.Value;
        }
        internal ActionResultSnapshot ReadAction(string actionId)
        {
            Assert.True(Coordinator.TryGetActionResultOnMainThread(actionId, out var action));
            Assert.NotNull(action);
            return action!;
        }
        internal FlightCheckpointTicket ReadDurableTicket() =>
            PluginJson.Deserialize<FlightCheckpointTicket>(File.ReadAllText(TicketPath))!;
        internal void SetCheckpointSnapshot(string sessionId)
        {
            Sessions.Snapshot.GameLoaded = true;
            Sessions.Snapshot.OwnedBySpherewright = true;
            Sessions.Snapshot.SessionId = sessionId;
            Sessions.Snapshot.SaveName = Ticket.OwnedSaveName;
            Sessions.Snapshot.LocalPlanetId = Ticket.OriginPlanetId;
            Sessions.Snapshot.GameTick = Ticket.SavedGameTick + 1;
            Sessions.Snapshot.CurrentSessionLoadedFromFlightCheckpoint = true;
            Sessions.Snapshot.FlightCheckpointId = Ticket.CheckpointId;
        }
        internal void AdoptExactCheckpoint()
        {
            SetCheckpointSnapshot(AdoptedSessionId);
            Sessions.SessionId = AdoptedSessionId;
            Sessions.FinishExpectedFlightCheckpointAdoptionForTest();
        }
        internal void ReplaceCheckpointBodyKeepingHeaderAndTimestamp()
        {
            var path = GameSave.SavePath(Ticket.CheckpointSaveName);
            var written = File.GetLastWriteTimeUtc(path);
            var bytes = File.ReadAllBytes(path);
            bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, written);
        }
        internal void FailSecureWrites() => File.WriteAllText(Path.Combine(Handoff, ".test-only-fail-secure-write"), "synthetic failure");
        internal void AllowSecureWrites() => File.Delete(Path.Combine(Handoff, ".test-only-fail-secure-write"));
        private static void WriteSave(string name, long tick, bool nativeWorldIdentity = false)
        {
            using var fixture = OwnedSavePrefixReaderTests.Fixture(identity: Identity, patch: 23,
                versionPatch: 35, versionBuild: 29151, gameDescVersion: 10);
            var path = GameSave.SavePath(name);
            File.WriteAllBytes(path, fixture.ToArray());
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
            stream.Position = 36;
            using var writer = new BinaryWriter(stream);
            writer.Write(tick);
            if (nativeWorldIdentity)
            {
                var world = new byte[44];
                BitConverter.GetBytes(1L).CopyTo(world, 0);
                BitConverter.GetBytes(64).CopyTo(world, 32);
                stream.Position = stream.Length - sizeof(int);
                writer.Write(world);
                stream.Position = 6;
                writer.Write(stream.Length);
            }
        }
        public void Dispose()
        {
            Sessions.Dispose();
            DSPGame.BeforeLoad = null;
            GameSave.Root = _previousRoot;
            TestWorldCoordinator.ReadinessError = _previousReadiness;
            DSPGame.LoadCalls = _previousLoads;
            DSPGame.DispatchCalls = _previousDispatches;
            DSPGame.LoadedName = _previousLoadedName;
            DSPGame.BeforeLoad = _previousBeforeLoad;
            var full = Path.GetFullPath(_root);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(full), temp, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(full).StartsWith("spherewright-checkpoint-reload-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to delete a test directory outside this fixture's exact temporary parent.");
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }
}
