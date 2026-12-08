using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Security;
using Spherewright.Plugin.Transport;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class FlightStartCoordinatorIntegrationTests
{
    [Theory]
    [InlineData("prerequisites")]
    [InlineData("cancel")]
    [InlineData("session_replaced")]
    public async Task TerminalDepartureEvidenceDoesNotReadLaterOrReplacementInventory(string failure)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        f.Action.BeforeInventory[101] = 8;
        SetInventory(8);
        f.Coordinator.StartSameStarForTest(f.Action);
        var pending = Assert.IsType<LargeSaveVerificationWorker.Request>(f.Coordinator.PendingRequestForTest(f.Action));
        await pending.Completion.WaitAsync(FirstEvidenceTestTimeout);

        GameMain.gameTick += 200;
        var terminalTick = GameMain.gameTick;
        SetInventory(5);
        if (failure == "cancel") f.Coordinator.CancelDepartureForTest(f.Action);
        else if (failure == "session_replaced")
        {
            f.Sessions.Snapshot.SessionId = "synthetic-replacement";
            f.Sessions.CheckpointVerificationGeneration++;
            GameMain.gameTick += 1000;
            SetInventory(320);
        }
        else f.Coordinator.RevalidateDepartureForTest =
            () => BridgeError.Create(BridgeErrorCodes.StaleState, "Changed prerequisites.", false, "");

        await AwaitFreshDeparture(f, pending);
        Assert.True(f.Action.Terminal);
        Assert.False(f.Action.RecoveryRequired);
        var recorded = f.Coordinator.SnapshotDepartureForTest(f.Action);
        GameMain.gameTick += 500;
        SetInventory(420);
        var later = f.Coordinator.SnapshotDepartureForTest(f.Action);
        Assert.Equal(recorded.CompletedAtGameTick, later.CompletedAtGameTick);
        Assert.Equal(recorded.Message, later.Message);
        if (failure == "session_replaced")
        {
            Assert.Null(recorded.CompletedAtGameTick);
            Assert.Empty(recorded.ItemDeltas);
            Assert.Empty(later.ItemDeltas);
            Assert.Contains("Terminal inventory was unavailable", later.Message);
        }
        else
        {
            Assert.Equal(terminalTick, recorded.CompletedAtGameTick);
            Assert.Equal(5, Assert.Single(recorded.ItemDeltas).AfterCount);
            Assert.Equal(-3, Assert.Single(later.ItemDeltas).Delta);
        }
        Assert.Equal(0, f.Coordinator.NativeFlightEntries);

        static void SetInventory(int count) =>
            GameMain.mainPlayer.package!.grids[0] = new TestPackageGrid { itemId = 101, count = count };
    }

    [Fact]
    public async Task CancellationDuringHashRetainsTheUnprovedSaveAndReleasesCapacity()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        using var releaseHash = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = f.Store.GetCheckpointVerifier(f.Root, out _, root => new LargeSaveVerificationWorker(
            root, FlightCheckpointStore.GeneratedCheckpointPrefix, () =>
            {
                entered.TrySetResult();
                Assert.True(releaseHash.Wait(FirstEvidenceTestTimeout));
            }))!;
        f.Coordinator.StartSameStarForTest(f.Action);
        var pending = Assert.IsType<LargeSaveVerificationWorker.Request>(f.Coordinator.PendingRequestForTest(f.Action));
        var original = ReadPending(f);
        try
        {
            await entered.Task.WaitAsync(FirstEvidenceTestTimeout);
            f.Coordinator.CancelDepartureForTest(f.Action);
            Assert.True(f.Action.Terminal);
            Assert.True(f.Store.HasPendingCreation);
            Assert.False(pending.Released.IsCompleted);
            Assert.Equal(0, f.Coordinator.NativeFlightEntries);
        }
        finally { releaseHash.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.Completion.WaitAsync(FirstEvidenceTestTimeout));
        await pending.Released.WaitAsync(FirstEvidenceTestTimeout);
        Assert.True(OpenStore(f).HasPendingCreation);
        using var next = worker.TryReserveCheckpoint(original.Destination, Fixture.Identity, GameMain.gameTick);
        Assert.NotNull(next);
        using var reopened = File.Open(original.Destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task VerificationTicksDoNotSpendEitherPhysicalWatchdog()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        var acceptedTick = GameMain.gameTick;
        f.Coordinator.StartSameStarForTest(f.Action);
        var pending = Assert.IsType<LargeSaveVerificationWorker.Request>(f.Coordinator.PendingRequestForTest(f.Action));
        GameMain.gameTick += 250_000;
        var departureTick = GameMain.gameTick;
        Assert.Equal(0, f.Coordinator.NativeFlightEntries);
        await AwaitFreshDeparture(f, pending);
        Assert.Equal(1, f.Coordinator.NativeFlightEntries);
        Assert.Equal(acceptedTick, f.Action.StartedAtGameTick);
        Assert.Equal(departureTick, f.Action.FlightControlStartedAtGameTick);
        Assert.Equal((false, false), NormalGameActionCoordinator.WatchdogsForTest(f.Action, departureTick));
        Assert.False(NormalGameActionCoordinator.WatchdogsForTest(f.Action, departureTick + 3600).Launch);
        Assert.True(NormalGameActionCoordinator.WatchdogsForTest(f.Action, departureTick + 3601).Launch);
        Assert.False(NormalGameActionCoordinator.WatchdogsForTest(f.Action, departureTick + 216_000).Flight);
        Assert.True(NormalGameActionCoordinator.WatchdogsForTest(f.Action, departureTick + 216_001).Flight);

        var synchronous = new NormalGameActionCoordinator.ActionRecord { StartedAtGameTick = acceptedTick };
        Assert.False(NormalGameActionCoordinator.WatchdogsForTest(synchronous, acceptedTick + 3600).Launch);
        Assert.True(NormalGameActionCoordinator.WatchdogsForTest(synchronous, acceptedTick + 3601).Launch);
    }

    [Theory]
    [InlineData("session_mark")]
    [InlineData("pre_native_setup")]
    [InlineData("expiry_after_arm")]
    [InlineData("arm_persistence")]
    [InlineData("native_entry")]
    public async Task PublishedCheckpointRemainsAssociatedAcrossPostPublicationFaults(string fault)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        f.Coordinator.StartSameStarForTest(f.Action);
        var pending = Assert.IsType<LargeSaveVerificationWorker.Request>(f.Coordinator.PendingRequestForTest(f.Action));
        await pending.Completion.WaitAsync(FirstEvidenceTestTimeout);
        var original = ReadPending(f);
        var nativeEntries = 0;
        var observedPublishedAssociation = false;
        f.Sessions.AfterFlightStartCheckpointMarked = ticket =>
        {
            Assert.Equal(ticket.CheckpointId, f.Action.FlightCheckpointId);
            Assert.Equal(f.Action.ActionId, ticket.LastAttemptActionId);
            Assert.False(FlightCheckpointStore.IsAttemptInFlight(f.ReadDurableTicket()));
            Assert.False(f.Store.HasPendingCreation);
            Assert.Throws<IOException>(() => File.OpenWrite(original.Destination).Dispose());
            observedPublishedAssociation = true;
            if (fault == "session_mark") throw new IOException("Synthetic session marking failure.");
            if (fault == "arm_persistence")
                File.WriteAllText(Path.Combine(f.Handoff, ".test-only-fail-secure-write"), "failure");
        };
        if (fault == "pre_native_setup")
            GameMain.mainPlayer.controller.actionBuild.BeforeBlueprintModeChange =
                () => throw new IOException("Synthetic pre-native setup failure.");
        f.Coordinator.BeforeNativeFlightEntry = () =>
        {
            nativeEntries++;
            Assert.True(FlightCheckpointStore.IsAttemptInFlight(f.ReadDurableTicket()));
            Assert.Throws<IOException>(() => File.OpenWrite(original.Destination).Dispose());
            throw new IOException("Synthetic native entry interruption.");
        };

        var beforeWrite = WindowsCurrentUserSecurity.BeforeSecureWrite;
        try
        {
            if (fault == "expiry_after_arm")
            {
                var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
                NormalGameActionCoordinator.SetDepartureDeadlineForTest(f.Action, deadline);
                WindowsCurrentUserSecurity.BeforeSecureWrite = (path, bytes) =>
                {
                    if (Path.GetDirectoryName(path) != f.Handoff || !Path.GetFileName(path).StartsWith(".flight-checkpoint-")) return;
                    var ticket = PluginJson.Deserialize<FlightCheckpointTicket>(System.Text.Encoding.UTF8.GetString(bytes))!;
                    if (ticket.LastAttemptStartedAtGameTick.HasValue)
                        while (DateTimeOffset.UtcNow < deadline) Thread.Sleep(10);
                };
            }
            await AwaitFreshDeparture(f, pending);
        }
        finally { WindowsCurrentUserSecurity.BeforeSecureWrite = beforeWrite; }

        Assert.True(observedPublishedAssociation);
        Assert.True(f.Action.Terminal);
        Assert.False(f.Action.RecoveryRequired);
        Assert.Equal(fault is "arm_persistence" or "native_entry" ? NormalActionStates.OutcomeUnknown : NormalActionStates.ActionFailed, f.Action.State);
        var durable = Assert.IsType<FlightCheckpointTicket>(OpenStore(f).CurrentTicket);
        Assert.Equal(durable.CheckpointId, f.Action.FlightCheckpointId);
        Assert.Equal(f.Action.ActionId, durable.LastAttemptActionId);
        Assert.Equal(fault == "native_entry", FlightCheckpointStore.IsAttemptInFlight(durable));
        Assert.Equal(fault == "native_entry" ? 1 : 0, nativeEntries);
        Assert.False(File.Exists(f.PendingPath));
        Assert.Same(f.Action, f.Coordinator.StartSameStarForTest(new NormalGameActionCoordinator.ActionRecord
            { SessionId = f.Action.SessionId, IdempotencyKey = f.Action.IdempotencyKey }));
        Assert.Equal(1, GameSave.FlightStartSaveCalls);
        using var reopened = File.Open(original.Destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}
