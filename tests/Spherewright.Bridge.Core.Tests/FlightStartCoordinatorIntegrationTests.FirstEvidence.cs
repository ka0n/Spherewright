using BepInEx.Logging;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Security;
using Spherewright.Plugin.Transport;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class FlightStartCoordinatorIntegrationTests
{
    private static readonly TimeSpan FirstEvidenceTestTimeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData(4096, false)]
    [InlineData(65L << 20, false)]
    [InlineData(4096, true)]
    public async Task FreshDepartureUsesOriginalSaveAndHoldsTheFileThroughTicketWriteAndNativeBoundary(
        long length, bool nativeThrows)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        string? path = null;
        var saves = 0;
        var hashCount = 0;
        var nativeEntries = 0;
        var ticketWriteSeen = false;
        var sourceRevision = f.Sessions.Snapshot.Revision;
        var sourceTick = GameMain.gameTick;
        Assert.NotNull(f.Store.GetCheckpointVerifier(f.Root, out _, root => new LargeSaveVerificationWorker(
            root, FlightCheckpointStore.GeneratedCheckpointPrefix, () => Interlocked.Increment(ref hashCount))));
        GameSave.FlightStartSave = name =>
        {
            saves++;
            var original = ReadPending(f);
            Assert.Equal(f.Action.ActionId, original.ActionId);
            Assert.Equal(f.Action.IdempotencyKey, original.IdempotencyKey);
            Assert.Equal(f.Sessions.CheckpointVerificationGeneration, original.SessionGeneration);
            Assert.Equal(f.Action.SessionId, original.Ticket.SourceSessionId);
            Assert.Equal(sourceRevision, original.Ticket.SourceRevision);
            Assert.Equal(sourceTick, original.Ticket.SavedGameTick);
            Assert.Equal(Fixture.Identity, GameMain.gameName);
            Assert.Empty(original.Ticket.CheckpointFileFingerprint);
            Assert.Equal(name, original.Ticket.CheckpointSaveName);
            path = GameSave.SavePath(name);
            Assert.Equal(path, original.Destination);
            Assert.False(File.Exists(path));
            Assert.Null(f.Store.CurrentTicket);
            Assert.True(OpenStore(f).HasPendingCreation);
            f.WriteSave(name, sourceTick, length: length);
            return true;
        };
        var beforeWrite = WindowsCurrentUserSecurity.BeforeSecureWrite;
        WindowsCurrentUserSecurity.BeforeSecureWrite = (file, bytes) =>
        {
            if (Path.GetDirectoryName(file) != f.Handoff || !Path.GetFileName(file).StartsWith(".flight-checkpoint-"))
                return;
            var ticket = PluginJson.Deserialize<FlightCheckpointTicket>(System.Text.Encoding.UTF8.GetString(bytes))!;
            if (ticket.LastAttemptStartedAtGameTick.HasValue)
            {
                Assert.True(ticketWriteSeen);
                Assert.False(f.Store.HasPendingCreation);
                Assert.Equal(ticket.CheckpointId, f.Action.FlightCheckpointId);
                Assert.Throws<IOException>(() => File.OpenWrite(path!).Dispose());
                return;
            }
            ticketWriteSeen = true;
            Assert.True(f.Store.HasPendingCreation);
            Assert.Null(f.Store.CurrentTicket);
            Assert.True(LargeSaveVerificationWorker.IsCanonicalRecoveryFingerprint(ticket.CheckpointFileFingerprint));
            Assert.Equal(sourceTick, ticket.SavedGameTick);
            Assert.Equal(f.Action.ActionId, ticket.LastAttemptActionId);
            Assert.Throws<IOException>(() => File.OpenWrite(path!).Dispose());
        };
        f.Coordinator.BeforeNativeFlightEntry = () =>
        {
            nativeEntries++;
            Assert.True(ticketWriteSeen);
            Assert.False(File.Exists(f.PendingPath));
            var durable = f.ReadDurableTicket();
            Assert.Equal(sourceTick, durable.SavedGameTick);
            Assert.Equal(GameMain.gameTick, durable.LastAttemptStartedAtGameTick);
            Assert.Equal(sourceRevision, durable.SourceRevision);
            Assert.Equal(sourceRevision + 1, f.Sessions.Snapshot.Revision);
            Assert.Equal(f.Action.ActionId, durable.LastAttemptActionId);
            Assert.Equal(Path.GetFileNameWithoutExtension(path), durable.CheckpointSaveName);
            Assert.Equal(durable.CheckpointId, f.Action.FlightCheckpointId);
            Assert.Throws<IOException>(() => File.OpenWrite(path!).Dispose());
            Assert.Throws<IOException>(() => Directory.Move(f.Root, f.Root + "-moved"));
            if (length > OwnedSaveRecoveryLease.MaximumFileBytes)
                Assert.Throws<InvalidDataException>(() => OwnedSaveRecoveryLease.Open(path!, Fixture.Identity).Dispose());
            if (nativeThrows) throw new IOException("Synthetic interruption at native entry.");
        };
        try
        {
            Assert.Same(f.Action, f.Coordinator.StartSameStarForTest(f.Action));
            Assert.Equal(1, saves);
            Assert.Equal(0, nativeEntries);
            Assert.True(f.Store.HasPendingCreation);
            Assert.False(f.Action.Terminal);
            var pending = Assert.IsType<LargeSaveVerificationWorker.Request>(f.Coordinator.PendingRequestForTest(f.Action));
            var sameKey = new NormalGameActionCoordinator.ActionRecord { SessionId = f.Action.SessionId,
                IdempotencyKey = f.Action.IdempotencyKey };
            Assert.Same(f.Action, f.Coordinator.StartSameStarForTest(sameKey));
            GameMain.gameTick += 240; // The current tick is not the historical save-boundary tick.
            await AwaitFreshDeparture(f, pending);
            Assert.Equal(length, pending.BytesHashed);
            Assert.Equal(1, hashCount);
            Assert.Equal(1, nativeEntries);
            Assert.Equal(nativeThrows ? NormalActionStates.OutcomeUnknown : NormalActionStates.WaitingForGame, f.Action.State);
            Assert.Same(f.Action, f.Coordinator.StartSameStarForTest(sameKey));
            Assert.Equal(1, GameSave.FlightStartSaveCalls);
            Assert.Equal(1, nativeEntries);
            Assert.NotNull(OpenStore(f).CurrentTicket);
            using var reopened = File.Open(path!, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { WindowsCurrentUserSecurity.BeforeSecureWrite = beforeWrite; }
    }

    [Theory]
    [InlineData("false")]
    [InlineData("throw")]
    [InlineData("save_boundary_changed")]
    [InlineData("existing")]
    [InlineData("wrong_identity")]
    [InlineData("wrong_tick")]
    [InlineData("wrong_version")]
    [InlineData("wrong_mode")]
    public async Task UnprovedCreationNeverPublishesCheckpointAuthorityOrDeparts(string failure)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        string? path = null;
        var beforeWrite = WindowsCurrentUserSecurity.BeforeSecureWrite;
        if (failure == "existing")
            WindowsCurrentUserSecurity.BeforeSecureWrite = (file, bytes) =>
            {
                if (file != f.PendingPath) return;
                var creation = PluginJson.Deserialize<FlightCheckpointCreation>(System.Text.Encoding.UTF8.GetString(bytes))!;
                path = creation.Destination;
                File.WriteAllText(path, "unexpected synthetic existing destination");
            };
        GameSave.FlightStartSave = name =>
        {
            path = GameSave.SavePath(name);
            f.WriteSave(name, failure == "wrong_tick" ? GameMain.gameTick - 1 : GameMain.gameTick,
                identity: failure == "wrong_identity" ? "synthetic-other-world" : Fixture.Identity,
                versionBuild: failure == "wrong_version" ? 29145 : 29151, peaceful: failure != "wrong_mode");
            if (failure == "save_boundary_changed") GameMain.gameTick++;
            if (failure == "throw") throw new IOException("Synthetic interrupted writer after possible mutation.");
            return failure != "false";
        };
        try
        {
            f.Coordinator.StartSameStarForTest(f.Action);
            if (f.Coordinator.PendingRequestForTest(f.Action) is { } pending)
                await AwaitFreshDeparture(f, pending);
            Assert.True(f.Action.Terminal);
            Assert.Equal(failure is "false" or "throw" or "save_boundary_changed"
                ? NormalActionStates.OutcomeUnknown : NormalActionStates.ActionFailed, f.Action.State);
            Assert.Equal(failure == "existing" ? 0 : 1, GameSave.FlightStartSaveCalls);
            Assert.Equal(0, f.Coordinator.NativeFlightEntries);
            Assert.Null(f.Store.CurrentTicket);
            Assert.Null(OpenStore(f).CurrentTicket);
            Assert.Equal(failure != "existing", OpenStore(f).HasPendingCreation);
            if (failure == "existing")
                Assert.Equal("unexpected synthetic existing destination", File.ReadAllText(path!));
            using var reopened = File.Open(path!, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { WindowsCurrentUserSecurity.BeforeSecureWrite = beforeWrite; }
    }

    [Theory]
    [InlineData("session")]
    [InlineData("revision")]
    [InlineData("generation")]
    [InlineData("owned_identity")]
    [InlineData("peaceful")]
    [InlineData("native_version")]
    [InlineData("origin")]
    [InlineData("destination")]
    [InlineData("action")]
    [InlineData("key")]
    [InlineData("root")]
    [InlineData("primary")]
    [InlineData("funding")]
    [InlineData("prerequisites")]
    [InlineData("write_blocker")]
    [InlineData("cancel")]
    [InlineData("expiry")]
    [InlineData("ticket_write_failure")]
    [InlineData("ticket_written_fence_uncertain")]
    public async Task FreshDepartureRechecksLiveContextAndReleasesOriginalEvidenceOnRefusal(string change)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        f.Coordinator.StartSameStarForTest(f.Action);
        var pending = Assert.IsType<LargeSaveVerificationWorker.Request>(f.Coordinator.PendingRequestForTest(f.Action));
        var original = ReadPending(f);
        await pending.Completion.WaitAsync(FirstEvidenceTestTimeout);
        Assert.Throws<IOException>(() => File.OpenWrite(original.Destination).Dispose());
        FileStream? blockedMarker = null;
        try
        {
            switch (change)
            {
                case "session": f.Sessions.Snapshot.SessionId = "synthetic-replacement"; break;
                case "revision": f.Sessions.Snapshot.Revision++; break;
                case "generation": f.Sessions.CheckpointVerificationGeneration++; break;
                case "owned_identity": f.Sessions.Snapshot.SaveName = "synthetic-different-identity"; break;
                case "peaceful": f.Sessions.Snapshot.PeacefulMode = PeacefulModeStates.ConfirmedCombat; break;
                case "native_version": f.Sessions.Snapshot.GameVersion = "0.10.35.29145"; break;
                case "origin": f.Sessions.Snapshot.LocalPlanetId++; break;
                case "destination": f.Action.Plan.DestinationPlanetId++; break;
                case "action": f.Action.ActionId = Guid.NewGuid().ToString("D"); break;
                case "key": f.Action.IdempotencyKey = Guid.NewGuid().ToString("D"); break;
                case "root": GameSave.Root = Directory.CreateDirectory(Path.Combine(f.Root, "changed-root")).FullName; break;
                case "primary": f.WriteSave(Fixture.Identity, original.Ticket.SavedGameTick + 1); break;
                case "funding":
                case "prerequisites":
                    f.Coordinator.RevalidateDepartureForTest = () => BridgeError.Create(
                        BridgeErrorCodes.StaleState, "Synthetic changed " + change, false, "");
                    break;
                case "write_blocker":
                    f.Sessions.Snapshot.WriteBlockers.Add(new WriteBlocker { Code = BridgeErrorCodes.WritesDisabled });
                    break;
                case "cancel": f.Coordinator.CancelDepartureForTest(f.Action); break;
                case "expiry": NormalGameActionCoordinator.SetDepartureDeadlineForTest(f.Action, DateTimeOffset.MinValue); break;
                case "ticket_write_failure": File.WriteAllText(Path.Combine(f.Handoff, ".test-only-fail-secure-write"), "failure"); break;
                case "ticket_written_fence_uncertain": blockedMarker = File.Open(f.PendingPath, FileMode.Open, FileAccess.Read, FileShare.Read); break;
            }
            await AwaitFreshDeparture(f, pending);
            Assert.Equal(0, f.Coordinator.NativeFlightEntries);
            Assert.Equal(1, GameSave.FlightStartSaveCalls);
            Assert.True(f.Action.Terminal);
            Assert.Equal(change is "ticket_write_failure" or "ticket_written_fence_uncertain"
                ? NormalActionStates.OutcomeUnknown : NormalActionStates.ActionFailed, f.Action.State);
            if (change is "funding" or "prerequisites") Assert.Contains("Synthetic changed " + change, f.Action.Message);
            var fenceRemains = change is "action" or "key" or "root"
                or "ticket_write_failure" or "ticket_written_fence_uncertain";
            Assert.Equal(fenceRemains, f.Store.HasPendingCreation);
            Assert.Null(f.Store.CurrentTicket);
            if (fenceRemains)
            {
                Assert.Equal(original.ActionId, ReadPending(f).ActionId);
                Assert.Equal(original.IdempotencyKey, ReadPending(f).IdempotencyKey);
            }
            else Assert.False(File.Exists(f.PendingPath));
            var restarted = OpenStore(f);
            Assert.Equal(fenceRemains, restarted.HasPendingCreation);
            Assert.Null(restarted.CurrentTicket);
            Assert.False(restarted.TryGetActiveTicket(original.Ticket.ReloadToken, out _, out _));
            if (change == "ticket_written_fence_uncertain")
                Assert.True(LargeSaveVerificationWorker.IsCanonicalRecoveryFingerprint(f.ReadDurableTicket().CheckpointFileFingerprint));
            else
                Assert.False(File.Exists(Path.Combine(f.Handoff, "flight-checkpoint.json")));
            using var reopened = File.Open(original.Destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { blockedMarker?.Dispose(); }
    }

    [Fact]
    public void RestartFencesEvenAnInterruptedMarkerWrite()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture(sameStar: true);
        var prior = f.CreateCompletedTicket();
        File.WriteAllText(f.PendingPath, "{");
        var restarted = OpenStore(f);
        Assert.True(restarted.HasPendingCreation);
        Assert.Null(restarted.CurrentTicket);
        Assert.False(restarted.TryGetActiveTicket(prior.ReloadToken, out _, out _));
    }

    private static FlightCheckpointCreation ReadPending(Fixture f)
    {
        using var reader = new StreamReader(new FileStream(f.PendingPath, FileMode.Open, FileAccess.Read, FileShare.Read));
        return PluginJson.Deserialize<FlightCheckpointCreation>(reader.ReadToEnd())!;
    }

    private static FlightCheckpointStore OpenStore(Fixture f) =>
        new("synthetic-bridge", "0.10.35.29151", new ManualLogSource(), f.Handoff);

    private static async Task AwaitFreshDeparture(Fixture f, LargeSaveVerificationWorker.Request pending)
    {
        try { await pending.Completion.WaitAsync(FirstEvidenceTestTimeout); }
        catch (Exception exception) when (exception is InvalidDataException || exception is OperationCanceledException) { }
        f.Coordinator.PumpDepartureForTest(f.Action);
        await pending.Released.WaitAsync(FirstEvidenceTestTimeout);
    }
}
