using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Security;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class FlightStartCoordinatorIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BusySharedCapacityRefusesBeforeCreationIntentOrSave(bool heldLeases)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        using var releaseHash = new ManualResetEventSlim(heldLeases);
        var hashEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = f.Store.GetCheckpointVerifier(f.Root, out _, root => new LargeSaveVerificationWorker(
            root, FlightCheckpointStore.GeneratedCheckpointPrefix, () =>
            {
                hashEntered.TrySetResult();
                Assert.True(releaseHash.Wait(FirstEvidenceTestTimeout));
            }))!;
        var first = SeedSource();
        var second = SeedSource();
        var requests = new List<LargeSaveVerificationWorker.Request>();
        var leases = new List<OwnedSaveRecoveryLease>();
        try
        {
            requests.Add(StartReloadVerification(first));
            await hashEntered.Task.WaitAsync(FirstEvidenceTestTimeout);
            if (heldLeases)
            {
                await HoldLease(requests[0]);
                requests.Add(StartReloadVerification(second));
                await HoldLease(requests[1]);
            }

            var action = f.Coordinator.StartSameStarForTest(f.Action);
            Assert.True(action.Terminal);
            Assert.Contains("busy", action.Message);
            Assert.Equal(0, GameSave.FlightStartSaveCalls);
            Assert.False(File.Exists(f.PendingPath));
            Assert.False(f.Store.HasPendingCreation);
            Assert.Null(f.Store.CurrentTicket);
            Assert.False(File.Exists(Path.Combine(f.Handoff, "flight-checkpoint.json")));
            Assert.Same(action, f.Coordinator.StartSameStarForTest(f.Action));
            Assert.Equal(0, GameSave.FlightStartSaveCalls);
        }
        finally
        {
            releaseHash.Set();
            foreach (var lease in leases) lease.Dispose();
            foreach (var request in requests)
            {
                await request.Completion.WaitAsync(FirstEvidenceTestTimeout);
                request.Dispose();
                await request.Released.WaitAsync(FirstEvidenceTestTimeout);
            }
        }

        using var available = worker.TryReserveCheckpoint(first.Path, Fixture.Identity, GameMain.gameTick);
        Assert.NotNull(available);

        (string Path, string Fingerprint) SeedSource()
        {
            var name = FlightCheckpointStore.GeneratedCheckpointPrefix + Guid.NewGuid().ToString("N");
            f.WriteSave(name, GameMain.gameTick);
            var path = GameSave.SavePath(name);
            using var known = OwnedSaveRecoveryLease.Open(path, Fixture.Identity);
            return (path, known.Fingerprint);
        }

        LargeSaveVerificationWorker.Request StartReloadVerification((string Path, string Fingerprint) source) =>
            Assert.IsType<LargeSaveVerificationWorker.Request>(worker.TryStart(Path.GetFileName(source.Path),
                Fixture.Identity, GameMain.gameTick, source.Fingerprint, CancellationToken.None, FirstEvidenceTestTimeout));

        async Task HoldLease(LargeSaveVerificationWorker.Request request)
        {
            await request.Completion.WaitAsync(FirstEvidenceTestTimeout);
            leases.Add(Assert.IsType<OwnedSaveRecoveryLease>(request.Take(_ => true)));
        }
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("no_marker")]
    [InlineData("partial_marker")]
    public void PreSaveRefusalReleasesWorkerAndFencesOnlyUncertainMarkerWrites(string failure)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        var previous = WindowsCurrentUserSecurity.BeforeSecureWrite;
        WindowsCurrentUserSecurity.BeforeSecureWrite = (path, _) =>
        {
            if (path != f.PendingPath) return;
            if (failure == "expiry")
            {
                f.Action.PreparedExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
                return;
            }
            if (failure == "partial_marker") File.WriteAllText(path, "{");
            throw new IOException("Synthetic marker write interruption.");
        };
        try
        {
            f.Coordinator.StartSameStarForTest(f.Action);
            Assert.True(f.Action.Terminal);
            Assert.Equal(0, GameSave.FlightStartSaveCalls);
            Assert.Equal(failure == "partial_marker", f.Store.HasPendingCreation);
            Assert.Equal(failure == "partial_marker", OpenStore(f).HasPendingCreation);
            Assert.Null(f.Store.CurrentTicket);
            var worker = f.Store.GetCheckpointVerifier(f.Root, out _)!;
            var slot = Path.Combine(f.Root, FlightCheckpointStore.GeneratedCheckpointPrefix + Guid.NewGuid().ToString("N") + ".dsv");
            using var permit = worker.TryReserveCheckpoint(slot, Fixture.Identity, GameMain.gameTick);
            Assert.NotNull(permit);
        }
        finally { WindowsCurrentUserSecurity.BeforeSecureWrite = previous; }
    }

    [Fact]
    public void RestartedCreationFenceBlocksActualNewWorldAndImportAdmissionsAndDisclosesStatus()
    {
        using var f = new Fixture(sameStar: true);
        var newWorld = new TestWorldCoordinator(true, 60, 30, 32, f.Sessions);
        var import = new UserSaveImportCoordinator(true, true, 60, 30, 32, f.Sessions,
            (_, _) => throw new InvalidOperationException("The fenced import must not reach journal publication."));
        var newWorldRequest = new Spherewright.Contracts.Testing.PrepareTestWorldRequest { GalaxySeed = 123, StarCount = 32 };
        var newWorldPlan = newWorld.PrepareOnMainThread(newWorldRequest).Value!;
        var importRequest = new PrepareUserSaveImportRequest { ExpectedRevision = f.Sessions.Revision };
        var previousWorld = GameMain.data;
        PreparedUserSaveImportPlan importPlan;
        try
        {
            f.Sessions.IsCurrentSessionOwned = false;
            GameMain.data = new() { gameName = "synthetic-unowned", localLoadedPlanetFactory = new object() };
            var preparedImport = import.PrepareOnMainThread(f.Action.SessionId, importRequest);
            Assert.True(preparedImport.Success, preparedImport.Error?.Message);
            importPlan = preparedImport.Value!;
        }
        finally { GameMain.data = previousWorld; }
        var ticket = f.Store.CreateDraft(Fixture.Identity, f.Action.SessionId, 7, 101, 201, "player", "star");
        ticket.SavedGameTick = GameMain.gameTick;
        f.Store.BeginCreation(new FlightCheckpointCreation(ticket, GameSave.SavePath(ticket.CheckpointSaveName),
            f.Action.ActionId, f.Action.IdempotencyKey, f.Sessions.CheckpointVerificationGeneration));
        f.Sessions.RemoteResumeCheckpoints = OpenStore(f);
        foreach (var idle in new[] { true, false })
        {
            var status = f.Sessions.DiscloseCheckpointCreationFenceForTest(idle);
            Assert.Contains(status.WriteBlockers, blocker => blocker.Message == FlightCheckpointStore.PendingCreationBlockerMessage);
            Assert.Contains(status.WriteBlockers, blocker => blocker.Message == GameSessionTracker.ManagedCopyWriterUnavailable);
            Assert.DoesNotContain("new-game.create", status.Capabilities);
            Assert.DoesNotContain("user-save.import.prepare", status.Capabilities);
            Assert.Contains(idle ? "owned-game.resume" : "session.safe-status", status.Capabilities);
        }

        Assert.Equal(BridgeErrorCodes.ServerBusy, newWorld.PrepareOnMainThread(newWorldRequest).Error!.Code);
        Assert.Equal(BridgeErrorCodes.ServerBusy, newWorld.CommitOnMainThread(new()
        {
            PlanToken = newWorldPlan.PlanToken, IdempotencyKey = Guid.NewGuid().ToString("D"),
        }).Error!.Code);
        Assert.Equal(BridgeErrorCodes.ServerBusy, import.PrepareOnMainThread(f.Action.SessionId, importRequest).Error!.Code);
        Assert.Equal(BridgeErrorCodes.ServerBusy, import.CommitOnMainThread(f.Action.SessionId, new()
        {
            PlanToken = importPlan.PlanToken, IdempotencyKey = Guid.NewGuid().ToString("D"),
            UserConfirmedInConversation = true, AcknowledgeOriginalSaveRemainsUnchanged = true,
            AcknowledgeJournalStartsAtImport = true,
        }).Error!.Code);
        Assert.Equal(0, GameSave.FlightStartSaveCalls);
        Assert.NotNull(f.Sessions.GetCheckpointCreationBlocker(CheckpointCreationOperation.OtherResume, Fixture.Identity));
        Assert.NotNull(f.Sessions.GetCheckpointCreationBlocker(CheckpointCreationOperation.ProtectedPrimaryResume, "other-world"));
        Assert.Null(f.Sessions.GetCheckpointCreationBlocker(CheckpointCreationOperation.ProtectedPrimaryResume, Fixture.Identity));
    }
}
