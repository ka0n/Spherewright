using BepInEx.Logging;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Journals;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Security;
using Spherewright.Plugin.Transport;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

[Collection("Owned resume native substitutes")]
public sealed class ManagedCopyImportTests : IDisposable
{
    private const string SourceName = "synthetic-original";
    private const long SavedTick = 12345;
    private const string GameVersion = OwnedWorldVersionCompatibilityPolicy.CurrentNativeVersion;
    private readonly string _root = Directory.CreateTempSubdirectory("spherewright-managed-copy-").FullName;
    private readonly byte[] _original = { 10, 1, 21, 78 };
    private readonly OwnedWorldResumeTicketStore _tickets;
    private readonly ExclusiveWriter _writer;
    private readonly FlightCheckpointStore _checkpointStore;
    private readonly GameSessionTracker _session = new();
    private readonly GameData? _previousWorld = GameMain.data;
    private readonly string _previousRoot = GameSave.Root;
    private readonly long _previousTick = GameMain.gameTick;

    private string Runtime => Path.Combine(_root, "runtime");
    private string Handoff => Path.Combine(_root, "handoff");
    private string Saves => Path.Combine(_root, "saves");
    private string OriginalPath => Path.Combine(Saves, SourceName + ".dsv");
    private string PendingPath => Path.Combine(Handoff, ManagedCopyImportStore.PendingFileName);

    public ManagedCopyImportTests()
    {
        Directory.CreateDirectory(Runtime);
        Directory.CreateDirectory(Saves);
        File.WriteAllBytes(OriginalPath, _original);
        _tickets = Restart();
        _writer = new ExclusiveWriter(Saves);
        _session.SessionId = Guid.NewGuid().ToString("D");
        _session.Revision = 8;
        _session.BindImportTicketStore(_tickets);
        _session.ImportWriterForTest = _writer;
        _checkpointStore = new FlightCheckpointStore("synthetic-import", GameVersion, new ManualLogSource(), Handoff);
        _session.SetPausedSaveCheckpoints(_checkpointStore);
        GameSave.Root = Saves;
        GameMain.gameTick = SavedTick;
        GameMain.data = new GameData
        {
            gameName = SourceName,
            localPlanet = new FlightStartTestPlanet { id = 201 },
            localLoadedPlanetFactory = new object(),
        };
    }

    [WindowsImportFact]
    public void CommitHoldsCopyThroughJournalAndTicketPublishesOnceAndPreservesOriginal()
    {
        _writer.BeforeEntry = destination =>
        {
            Assert.False(_session.IsCurrentSessionOwned);
            var pending = Restart().ManagedCopyImports.Pending;
            Assert.Equal(ManagedCopyImportStages.NativePending, pending?.Stage);
            Assert.Contains(_session.ImportWriteBlockersForTest(), b => b.Code == BridgeErrorCodes.ActionOutcomeUnknown);
            Assert.Equal(_session.SessionId, pending!.Intent.SessionId);
            Assert.Equal(_session.Revision, pending.Intent.Revision);
            Assert.Equal(destination, pending.Intent.Destination);
        };
        var coordinator = Coordinator((copy, tick) =>
        {
            Assert.False(_session.IsCurrentSessionOwned);
            Assert.Equal(8, _session.Revision);
            Assert.Equal(ManagedCopyImportStages.CopyVerified, Restart().ManagedCopyImports.Pending?.Stage);
            if (OperatingSystem.IsWindows())
                Assert.Throws<IOException>(() => File.Move(GameSave.SavePath(copy), GameSave.SavePath("substitute")));
            return AttachJournal(copy, tick);
        });
        var request = Confirm(coordinator);
        var result = coordinator.CommitOnMainThread(_session.SessionId, request);
        Assert.True(result.Success);
        Assert.Equal(NormalActionStates.Executing, result.Value!.State);
        var action = FinishImport(coordinator, result.Value.ActionId);
        Assert.True(action.Succeeded, action.Message);
        var originalReplay = coordinator.CommitOnMainThread(_session.SessionId, request).Value!;
        Assert.Equal(SavedTick, originalReplay.SavedGameTick);
        Assert.Equal(_session.SessionId, originalReplay.SessionId);
        Assert.True(_session.IsCurrentSessionOwned);
        Assert.Equal(9, _session.Revision);
        Assert.Equal(_session.OwnedSaveName, GameMain.data!.gameName);
        Assert.False(File.Exists(PendingPath));
        Assert.Equal(_original, File.ReadAllBytes(OriginalPath));
        Assert.True(originalReplay.IdempotentReplay);
        Assert.Equal(1, _writer.Calls);

        var restarted = Restart();
        var receipt = restarted.ManagedCopyImports.FindCompleted(result.Value.ActionId);
        Assert.NotNull(receipt);
        using var lease = OwnedSaveRecoveryLease.Open(receipt.Intent.Destination, receipt.Intent.CopyName);
        Assert.Equal(lease.ContentFingerprint, receipt.CopyFingerprint);
        Assert.True(restarted.TryGetActiveTicket(restarted.CurrentResumeToken!, out var ticket, out _));
        Assert.Equal(result.Value.ActionId, ticket!.ManagedCopyImportActionId);
        Assert.Equal(SavedTick, ticket.GameplayJournalCheckpoint!.TrackingStartedAtGameTick);
        Assert.False(ticket.GameplayJournalCheckpoint.HistoricalCoverageComplete);
        Assert.Equal(0, ticket.GameplayJournalCheckpoint.MinimumDurableThroughSequence);
    }

    [WindowsImportFact]
    public void LargeImportUsesOriginalHandleAndHistoricalBaselineWhileLiveTicksAdvance()
    {
        _writer.Length = 65L * 1024 * 1024;
        using var hashing = new ManualResetEventSlim();
        using var releaseWorker = new ManualResetEventSlim();
        var worker = SharedWorker(() =>
        {
            hashing.Set();
            if (!releaseWorker.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        });
        var historicalItem = 1001;
        var coordinator = new UserSaveImportCoordinator(true, true, 60, 10, 10, _session, (copy, savedTick) =>
        {
            Assert.Equal(SavedTick, GameMain.gameTick);
            Assert.Equal(SavedTick, savedTick);
            var observedAtSave = historicalItem;
            return () =>
            {
                Assert.Equal(SavedTick + 120, GameMain.gameTick);
                Assert.True(_writer.HeldHandle!.CanRead);
                Assert.Throws<IOException>(() => File.OpenWrite(GameSave.SavePath(copy)).Dispose());
                return AttachJournal(copy, savedTick, GameVersion, observedAtSave);
            };
        });
        var commit = Confirm(coordinator);
        var result = coordinator.CommitOnMainThread(_session.SessionId, commit).Value!;
        try
        {
            Assert.Equal(NormalActionStates.Executing, result.State);
            Assert.True(hashing.Wait(TimeSpan.FromSeconds(15)));
            var pending = Assert.IsType<ManagedCopyImportRecord>(Restart().ManagedCopyImports.Pending);
            Assert.Equal(ManagedCopyImportStages.NativeCompleted, pending.Stage);
            Assert.Equal(result.ActionId, pending.Intent.ActionId);
            Assert.Equal(commit.IdempotencyKey, pending.Intent.IdempotencyKey);
            Assert.False(_session.IsCurrentSessionOwned);
            Assert.False(_session.TrySaveOwnedWorldNowOnMainThread(out _));
            Assert.Null(worker.TryReserveCheckpoint(NewCheckpointPath(), pending.Intent.CopyName, SavedTick));
            Assert.Throws<IOException>(() => File.Open(pending.Intent.Destination, FileMode.Open,
                FileAccess.Read, FileShare.Read).Dispose());

            var replay = coordinator.CommitOnMainThread(_session.SessionId, commit).Value!;
            Assert.True(replay.IdempotentReplay);
            Assert.Equal(result.ActionId, replay.ActionId);
            Assert.Equal(NormalActionStates.Executing, replay.State);
            GameMain.gameTick = SavedTick + 120;
            historicalItem = 1002;
        }
        finally { releaseWorker.Set(); }

        var complete = FinishImport(coordinator, result.ActionId);
        Assert.True(complete.Succeeded, complete.Message);
        Assert.Equal(SavedTick + 120, complete.CompletedAtGameTick);
        Assert.Equal(1, _writer.Calls);
        Assert.False(_writer.HeldHandle!.CanRead);
        Assert.True(_session.IsCurrentSessionOwned);
        var restarted = Restart();
        var receipt = restarted.ManagedCopyImports.FindCompleted(result.ActionId)!;
        Assert.Equal(SavedTick, receipt.Intent.SavedTick);
        Assert.Equal(_writer.Length, new FileInfo(receipt.Intent.Destination).Length);
        Assert.True(restarted.TryGetActiveTicket(restarted.CurrentResumeToken!, out var ticket, out _));
        Assert.Equal(SavedTick, ticket!.MinimumGameTick);
        var journal = PluginJson.Deserialize<GameplayJournalDocument>(File.ReadAllText(Path.Combine(Runtime, "journals",
            $"gameplay-{ticket.GameplayJournalCheckpoint!.JournalId}.json")))!;
        Assert.Equal(SavedTick, journal.TrackingStartedAtGameTick);
        Assert.Equal(new[] { 1001 }, journal.HistoricalProductionLineItemIds);
        Assert.Empty(journal.Entries);
    }

    [WindowsImportFact]
    public void CheckpointReservationRefusesImportBeforeFenceOrWriter()
    {
        using var checkpoint = SharedWorker().TryReserveCheckpoint(NewCheckpointPath(), "synthetic-owned", SavedTick);
        Assert.NotNull(checkpoint);
        var coordinator = Coordinator();
        var request = Confirm(coordinator);
        var result = coordinator.CommitOnMainThread(_session.SessionId, request).Value!;
        Assert.Equal(NormalActionStates.ActionFailed, result.State);
        Assert.True(coordinator.TryGetActionResultOnMainThread(result.ActionId, out var failed));
        Assert.Contains("shared save verifier", failed!.Message);
        Assert.Null(Restart().ManagedCopyImports.Pending);
        Assert.Equal(0, _writer.Calls);
        Assert.False(_session.IsCurrentSessionOwned);
    }

    [WindowsImportTheory]
    [InlineData("world")]
    [InlineData("session")]
    [InlineData("revision")]
    [InlineData("identity")]
    [InlineData("mode")]
    [InlineData("root")]
    [InlineData("tick-regression")]
    public void VerificationCompletionCannotPublishAfterLiveBindingDrift(string drift)
    {
        var coordinator = Coordinator();
        var commit = Confirm(coordinator);
        var original = coordinator.CommitOnMainThread(_session.SessionId, commit).Value!;
        Assert.Equal(NormalActionStates.Executing, original.State);
        switch (drift)
        {
            case "world": GameMain.data = new GameData(); break;
            case "session": _session.SessionId = Guid.NewGuid().ToString("D"); break;
            case "revision": _session.Revision++; break;
            case "identity": GameMain.data!.gameName = SourceName; break;
            case "mode": GameMain.data!.gameDesc.isPeaceMode = false; break;
            case "root": GameSave.Root = Handoff; break;
            case "tick-regression": GameMain.gameTick--; break;
        }

        Assert.Equal(NormalActionStates.OutcomeUnknown, FinishImport(coordinator, original.ActionId).State);
        var restarted = Restart();
        var pending = Assert.IsType<ManagedCopyImportRecord>(restarted.ManagedCopyImports.Pending);
        Assert.Equal(ManagedCopyImportStages.NativeCompleted, pending.Stage);
        Assert.Equal(original.ActionId, pending.Intent.ActionId);
        Assert.Equal(commit.IdempotencyKey, pending.Intent.IdempotencyKey);
        Assert.Null(restarted.CurrentResumeToken);
        Assert.Null(restarted.ManagedCopyImports.FindCompleted(original.ActionId));
        Assert.False(_writer.HeldHandle!.CanRead);
        Assert.False(_session.IsCurrentSessionOwned);
        Assert.Equal(1, _writer.Calls);
    }

    [WindowsImportFact]
    public void StoppingPendingVerificationRetainsOriginalActionAndClosesHandle()
    {
        using var hashing = new ManualResetEventSlim();
        using var releaseWorker = new ManualResetEventSlim();
        SharedWorker(() =>
        {
            hashing.Set();
            if (!releaseWorker.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
        });
        var coordinator = Coordinator();
        var commit = Confirm(coordinator);
        var original = coordinator.CommitOnMainThread(_session.SessionId, commit).Value!;
        try
        {
            Assert.Equal(NormalActionStates.Executing, original.State);
            Assert.True(hashing.Wait(TimeSpan.FromSeconds(15)));
            coordinator.CancelPendingOnMainThread();
            Assert.Equal(NormalActionStates.OutcomeUnknown, FinishImport(coordinator, original.ActionId).State);
        }
        finally { releaseWorker.Set(); }

        Assert.True(SpinWait.SpinUntil(() => !_writer.HeldHandle!.CanRead, TimeSpan.FromSeconds(15)));
        var restarted = Restart();
        Assert.Equal(original.ActionId, restarted.ManagedCopyImports.Pending?.Intent.ActionId);
        Assert.Equal(commit.IdempotencyKey, restarted.ManagedCopyImports.Pending?.Intent.IdempotencyKey);
        Assert.Equal(ManagedCopyImportStages.NativeCompleted, restarted.ManagedCopyImports.Pending?.Stage);
        Assert.False(_session.IsCurrentSessionOwned);
        Assert.Equal(1, _writer.Calls);
    }

    [WindowsImportFact]
    public void ExpiredHeldProofCannotPublishOrRetireTheOriginalImport()
    {
        var intent = NewIntent();
        var liveName = SourceName;
        var maximumAge = TimeSpan.FromSeconds(2);
        Assert.Equal(ManagedCopyImportOutcome.Verifying, ManagedCopyImport.Start(_tickets.ManagedCopyImports,
            _writer, SharedWorker(), intent, adopted => liveName == (adopted ? intent.CopyName : SourceName),
            () => liveName = intent.CopyName, () => () => throw new InvalidOperationException("The expired proof must not publish a journal."),
            _ => throw new InvalidOperationException("The expired proof must not arm a ticket."),
            () => throw new InvalidOperationException("The expired proof must not publish ownership."),
            out var pending, out _, maximumAge: maximumAge));
        using var verification = Assert.IsType<ManagedCopyImport.Verification>(pending);
        Assert.True(SpinWait.SpinUntil(() => verification.Completion.IsCompleted, maximumAge));
        Assert.True(verification.Completion.IsCompletedSuccessfully);
        Assert.True(SpinWait.SpinUntil(() => !_writer.HeldHandle!.CanRead, maximumAge + TimeSpan.FromSeconds(2)));
        Assert.Equal(ManagedCopyImportOutcome.Unresolved, verification.FinishOnMainThread(out _));
        var restarted = Restart();
        Assert.Equal(intent.ActionId, restarted.ManagedCopyImports.Pending?.Intent.ActionId);
        Assert.Equal(intent.IdempotencyKey, restarted.ManagedCopyImports.Pending?.Intent.IdempotencyKey);
        Assert.Equal(ManagedCopyImportStages.NativeCompleted, restarted.ManagedCopyImports.Pending?.Stage);
        Assert.Null(restarted.CurrentResumeToken);
        Assert.Equal(1, _writer.Calls);
    }

    private LargeSaveVerificationWorker SharedWorker(Action? afterFirstChunk = null) =>
        _checkpointStore.GetCheckpointVerifier(Saves, out _, root => new LargeSaveVerificationWorker(root,
            FlightCheckpointStore.GeneratedCheckpointPrefix, afterFirstChunk, includeManagedCopies: true))!;

    private string NewCheckpointPath() =>
        GameSave.SavePath(FlightCheckpointStore.GeneratedCheckpointPrefix + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RefusalOfExistingDestinationOccursBeforeFenceAndNativeEntry()
    {
        var intent = NewIntent();
        File.WriteAllBytes(intent.Destination, _original);
        Assert.Equal(ManagedCopyImportOutcome.Refused, Execute(intent));
        Assert.Equal(0, _writer.Calls);
        Assert.Null(Restart().ManagedCopyImports.Blocker);
        Assert.Equal(_original, File.ReadAllBytes(intent.Destination));
        Assert.Equal(_original, File.ReadAllBytes(OriginalPath));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TransactionFencesIndependentlyBlockNewWritesAndDiscloseEachOriginalRecord(bool checkpoint, bool import)
    {
        var creationStore = SetCreationFence(checkpoint ? "synthetic-protected-primary" : null);
        var importIntent = NewIntent();
        if (import) _tickets.ManagedCopyImports.Begin(importIntent);

        var blockers = _session.ImportWriteBlockersForTest();
        Assert.Equal(checkpoint, blockers.Any(b => b.Message == FlightCheckpointStore.PendingCreationBlockerMessage));
        Assert.Equal(import, blockers.Any(b => b.Code == BridgeErrorCodes.ActionOutcomeUnknown));
        foreach (var idle in new[] { true, false })
        {
            var status = _session.DiscloseCheckpointCreationFenceForTest(idle);
            Assert.Equal(checkpoint, status.WriteBlockers.Any(b => b.Message == FlightCheckpointStore.PendingCreationBlockerMessage));
            Assert.Equal(import, status.WriteBlockers.Any(b => b.Code == BridgeErrorCodes.ActionOutcomeUnknown));
            Assert.DoesNotContain("new-game.create", status.Capabilities);
            Assert.DoesNotContain("user-save.import.prepare", status.Capabilities);
            Assert.DoesNotContain("flight-checkpoint.reload", status.Capabilities);
        }

        Assert.False(_session.TrySaveOwnedWorldNowOnMainThread(out _));
        Assert.False(new TestWorldCoordinator(true, 60, 10, 10, _session)
            .PrepareOnMainThread(new() { GalaxySeed = 123, StarCount = 32 }).Success);
        Assert.False(Coordinator().PrepareOnMainThread(_session.SessionId, new() { ExpectedRevision = _session.Revision }).Success);
        Assert.Equal(checkpoint, creationStore.HasPendingCreation);
        Assert.Equal(import ? importIntent.ActionId : null, Restart().ManagedCopyImports.Pending?.Intent.ActionId);
        Assert.Equal(0, _writer.Calls);
    }

    [WindowsImportTheory]
    [InlineData(null, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(null, true, false, true)]
    [InlineData(null, true, true, false)]
    [InlineData(true, true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, false)]
    public void PausedPrimaryOpeningRequiresEveryPendingFenceToPermitTheSameIdentity(
        bool? checkpointMatches, bool import, bool importTargetsPrimary, bool allowed)
    {
        var primary = NewIntent();
        Assert.Equal(ManagedCopyImportOutcome.Published, Execute(primary));
        var token = _tickets.CurrentResumeToken!;
        var creationStore = SetCreationFence(checkpointMatches switch
        {
            true => primary.CopyName,
            false => "synthetic-other-primary",
            _ => null,
        });
        if (import)
        {
            var pending = NewIntent();
            if (importTargetsPrimary)
            {
                pending.CopyName = primary.CopyName;
                pending.Destination = primary.Destination;
            }
            _tickets.ManagedCopyImports.Begin(pending);
        }

        var restarted = Restart();
        var resume = new OwnedWorldResumeCoordinator(true, 60, 10, 10, _session, restarted);
        var opened = resume.PrepareOnMainThread(new()
        {
            ResumeToken = token, RecoveryMode = OwnedWorldResumeModes.OpenSavedPrimary,
        });
        Assert.Equal(!importTargetsPrimary, opened.Success);
        if (allowed)
        {
            Assert.True(opened.Value!.OpensSavedWorldOnly);
            Assert.True(opened.Value.UserConfirmationRequired);
            Assert.DoesNotContain(opened.Value.CommitBlockers,
                blocker => blocker.Message == FlightCheckpointStore.PendingCreationBlockerMessage);
        }
        else if (opened.Success)
        {
            Assert.Contains(opened.Value!.CommitBlockers,
                blocker => blocker.Message == FlightCheckpointStore.PendingCreationBlockerMessage);
            var dispatches = DSPGame.DispatchCalls;
            Assert.Equal(BridgeErrorCodes.ServerBusy, resume.CommitOnMainThread(new()
            {
                PlanToken = opened.Value.PlanToken, IdempotencyKey = Guid.NewGuid().ToString("D"),
                UserConfirmedInConversation = true, ConfirmationDigest = opened.Value.ConfirmationDigest,
            }).Error?.Code);
            Assert.Equal(dispatches, DSPGame.DispatchCalls);
        }
        Assert.Equal(checkpointMatches is null && !import, resume.PrepareOnMainThread(new() { ResumeToken = token }).Success);
        Assert.Equal(checkpointMatches.HasValue, creationStore.HasPendingCreation);
        Assert.Equal(import, restarted.ManagedCopyImports.Pending is not null);
    }

    private FlightCheckpointStore SetCreationFence(string? identity)
    {
        var store = new FlightCheckpointStore("synthetic-import", GameVersion, new ManualLogSource(), Handoff);
        if (identity is not null)
        {
            var ticket = store.CreateDraft(identity, _session.SessionId!, _session.Revision, 201, 202, "player", "star");
            ticket.SavedGameTick = SavedTick;
            store.BeginCreation(new FlightCheckpointCreation(ticket, GameSave.SavePath(ticket.CheckpointSaveName),
                Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"), _session.CheckpointVerificationGeneration));
            store = new FlightCheckpointStore("synthetic-import", GameVersion, new ManualLogSource(), Handoff);
        }
        _session.SetPausedSaveCheckpoints(store);
        return store;
    }

    [Fact]
    public void RefusalOfAliasedRootOccursBeforeAnyNativeEntry()
    {
        var alias = Path.Combine(_root, "alias");
        try { Directory.CreateSymbolicLink(alias, Saves); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Windows without symlink privileges: the alias fixture is unavailable.
            return;
        }
        var writer = new ExclusiveWriter(alias);
        var intent = NewIntent();
        intent.Destination = Path.Combine(alias, intent.CopyName + ".dsv");
        Assert.Equal(ManagedCopyImportOutcome.Refused, Execute(intent, writer: writer));
        Assert.Equal(0, writer.Calls);
        Assert.Null(Restart().ManagedCopyImports.Blocker);
    }

    [Fact]
    public void RefusalOfNoncanonicalRootIsIndependentOfSymlinkPrivilege()
    {
        var writer = new ExclusiveWriter(Path.Combine(Saves, "..", "saves"));
        Assert.Equal(ManagedCopyImportOutcome.Refused, Execute(NewIntent(), writer: writer));
        Assert.Equal(0, writer.Calls);
        Assert.Null(Restart().ManagedCopyImports.Blocker);
    }

    [WindowsImportTheory]
    [InlineData("false-before", ManagedCopyImportStages.NativePending, false)]
    [InlineData("false-after", ManagedCopyImportStages.NativePending, true)]
    [InlineData("throw-before", ManagedCopyImportStages.NativePending, false)]
    [InlineData("throw-after", ManagedCopyImportStages.NativePending, true)]
    [InlineData("substitution", ManagedCopyImportStages.NativeCompleted, false)]
    [InlineData("wrong-live-name", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("wrong-identity", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("wrong-version", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("wrong-tick", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("non-peaceful", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("wrong-sandbox", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("malformed", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("closed-handle", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("oversize", ManagedCopyImportStages.NativeCompleted, true)]
    [InlineData("occupied-at-create", ManagedCopyImportStages.NativePending, true)]
    public void NativeEntryOrHeldEvidenceFailureRetainsOriginalFence(string fault, string stage, bool destinationExists)
    {
        var intent = NewIntent();
        _writer.Fault = fault;
        Assert.Equal(ManagedCopyImportOutcome.Unresolved, Execute(intent));
        Assert.Equal(1, _writer.Calls);
        var pending = Restart().ManagedCopyImports.Pending;
        Assert.Equal(stage, pending?.Stage);
        Assert.Equal(intent.ActionId, pending?.Intent.ActionId);
        Assert.Equal(intent.IdempotencyKey, pending?.Intent.IdempotencyKey);
        Assert.Equal(destinationExists, File.Exists(intent.Destination));
        Assert.False(_session.IsCurrentSessionOwned);
        Assert.Equal(_original, File.ReadAllBytes(OriginalPath));
        Assert.Equal(ManagedCopyImportOutcome.Refused, Execute(NewIntent()));
        Assert.Equal(1, _writer.Calls);
    }

    [WindowsImportFact]
    public void ConclusivelyUnusedPendingRecordIsRetired()
    {
        var matches = 0;
        Assert.Equal(ManagedCopyImportOutcome.Refused, Execute(NewIntent(), _ => ++matches == 1));
        Assert.Equal(0, _writer.Calls);
        Assert.Null(Restart().ManagedCopyImports.Blocker);
    }

    [Theory]
    [InlineData("world", BridgeErrorCodes.StaleSession)]
    [InlineData("session", BridgeErrorCodes.StaleSession)]
    [InlineData("revision", BridgeErrorCodes.StaleRevision)]
    [InlineData("source-identity", BridgeErrorCodes.StaleState)]
    [InlineData("live-mode", BridgeErrorCodes.PeacefulModeRequired)]
    public void ConfirmedPlanRefusesChangedSourceBeforeNativeEntry(string change, string expected)
    {
        var coordinator = Coordinator();
        var request = Confirm(coordinator);
        var session = _session.SessionId;
        switch (change)
        {
            case "world": GameMain.data = new GameData(); break;
            case "session": session = Guid.NewGuid().ToString("D"); break;
            case "revision": _session.Revision++; break;
            case "source-identity": GameMain.data!.gameName = "changed"; break;
            case "live-mode": GameMain.data!.gameDesc.isPeaceMode = false; break;
        }
        Assert.Equal(expected, coordinator.CommitOnMainThread(session, request).Error?.Code);
        Assert.Equal(0, _writer.Calls);
        Assert.Null(Restart().ManagedCopyImports.Blocker);
    }

    [Fact]
    public void MissingAcknowledgementAndUnqualifiedWriterBothPreventNativeEntry()
    {
        _session.ImportWriterForTest = null;
        var coordinator = Coordinator();
        var prepared = coordinator.PrepareOnMainThread(_session.SessionId, new() { ExpectedRevision = _session.Revision });
        Assert.Contains(prepared.Value!.CommitBlockers, b => b.Code == BridgeErrorCodes.ActionRejected);
        var request = Confirm(coordinator);
        request.AcknowledgeJournalStartsAtImport = false;
        Assert.Equal(BridgeErrorCodes.UserConfirmationRequired, coordinator.CommitOnMainThread(_session.SessionId, request).Error?.Code);
        request.AcknowledgeJournalStartsAtImport = true;
        Assert.Equal(BridgeErrorCodes.ActionRejected, coordinator.CommitOnMainThread(_session.SessionId, request).Error?.Code);
        Assert.Equal(0, _writer.Calls);
        Assert.False(File.Exists(PendingPath));
    }

    [WindowsImportTheory]
    [InlineData("journal", ManagedCopyImportStages.CopyVerified)]
    [InlineData("ticket", ManagedCopyImportStages.JournalReady)]
    [InlineData("runtime-ticket", ManagedCopyImportStages.JournalReady)]
    [InlineData("handoff-ticket", ManagedCopyImportStages.JournalReady)]
    [InlineData("runtime-mismatch", ManagedCopyImportStages.JournalReady)]
    [InlineData("handoff-mismatch", ManagedCopyImportStages.JournalReady)]
    [InlineData("armed-ticket", ManagedCopyImportStages.JournalReady)]
    [InlineData("completion-rename", ManagedCopyImportStages.Complete)]
    public void PublicationFailuresRetainFenceAcrossRestart(string fault, string expectedStage)
    {
        var intent = NewIntent();
        OwnedWorldGameplayJournalCheckpoint Journal()
        {
            if (fault == "journal")
            {
                var dir = Path.Combine(Runtime, "journals");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, ".test-only-fail-secure-write"), "");
            }
            return AttachJournal(intent.CopyName, intent.SavedTick);
        }
        string Arm(OwnedWorldGameplayJournalCheckpoint checkpoint)
        {
            Assert.NotNull(Restart().ManagedCopyImports.Blocker);
            Assert.False(_session.IsCurrentSessionOwned);
            if (fault is "ticket" or "runtime-ticket")
                Directory.CreateDirectory(Path.Combine(Runtime, "owned-world-resume.json"));
            if (fault is "ticket" or "handoff-ticket")
                Directory.CreateDirectory(Path.Combine(Handoff, "owned-world-resume.json"));
            if (fault is "runtime-mismatch" or "handoff-mismatch")
                File.WriteAllText(Path.Combine(fault == "runtime-mismatch" ? Runtime : Handoff,
                    ".test-only-mismatch-import-ticket"), "");
            var digest = _tickets.ArmFromManagedCopyImport(intent, checkpoint);
            var restarted = Restart();
            Assert.Null(restarted.CurrentResumeToken);
            var persisted = PluginJson.Deserialize<OwnedWorldResumeTicket>(
                File.ReadAllText(Path.Combine(Handoff, "owned-world-resume.json")));
            Assert.False(restarted.TryGetActiveTicket(persisted!.ResumeToken, out _, out _));
            Assert.False(restarted.ManagedCopyImports.AllowsSavedPrimaryOpen(intent.CopyName));
            Assert.True(restarted.ManagedCopyImports.AllowsSavedPrimaryOpen("unrelated-protected-primary"));
            if (fault == "armed-ticket") throw new IOException("Synthetic interruption at ticket publication.");
            if (fault == "completion-rename")
                File.WriteAllText(Path.Combine(Handoff, $"managed-copy-import-{intent.ActionId}.json"), "{}");
            return digest;
        }
        Assert.Equal(ManagedCopyImportOutcome.Unresolved, Execute(intent, attach: Journal, arm: Arm));
        var restarted = Restart();
        Assert.Equal(expectedStage, restarted.ManagedCopyImports.Pending?.Stage);
        Assert.Equal(intent.ActionId, restarted.ManagedCopyImports.Pending?.Intent.ActionId);
        Assert.Equal(intent.IdempotencyKey, restarted.ManagedCopyImports.Pending?.Intent.IdempotencyKey);
        Assert.Null(restarted.CurrentResumeToken);
        Assert.Null(restarted.ManagedCopyImports.FindCompleted(intent.ActionId));
        Assert.True(File.Exists(intent.Destination));
        Assert.False(_session.IsCurrentSessionOwned);
        Assert.Equal(ManagedCopyImportOutcome.Refused, Execute(NewIntent()));
        Assert.Equal(1, _writer.Calls);
    }

    [WindowsImportFact]
    public void DurableCompletionSurvivesInterruptedLivePublication()
    {
        var intent = NewIntent();
        Assert.Equal(ManagedCopyImportOutcome.CompletedUnpublished,
            Execute(intent, publish: () => throw new IOException("Synthetic publication interruption.")));
        var restarted = Restart();
        Assert.Null(restarted.ManagedCopyImports.Blocker);
        Assert.NotNull(restarted.ManagedCopyImports.FindCompleted(intent.ActionId));
        Assert.NotNull(restarted.CurrentResumeToken);
        Assert.False(_session.IsCurrentSessionOwned);
        _session.BindImportTicketStore(restarted);
        Assert.True(Coordinator().TryGetActionResultOnMainThread(intent.ActionId, out var action));
        Assert.Equal(NormalActionStates.Completed, action!.State);
    }

    [WindowsImportTheory]
    [InlineData(OwnedWorldResumeModes.Default)]
    [InlineData(OwnedWorldResumeModes.OpenSavedPrimary)]
    [InlineData(OwnedWorldResumeModes.ReauthorizeExpiredPrimary)]
    [InlineData(OwnedWorldResumeModes.ReauthorizeVersionChangedPrimary)]
    public void InitialExactPrimaryRequiresCompletedContentProof(string mode)
    {
        var intent = NewIntent();
        var sourceStore = _tickets;
        var targetVersion = GameVersion;
        if (mode == OwnedWorldResumeModes.ReauthorizeVersionChangedPrimary)
        {
            intent.GameVersion = OwnedWorldVersionCompatibilityPolicy.LatestPatchVersion;
            _writer.NativeBuild = 29131;
            sourceStore = Restart(intent.GameVersion);
            targetVersion = OwnedWorldVersionCompatibilityPolicy.NextPatchVersion;
        }
        Assert.Equal(ManagedCopyImportOutcome.CompletedUnpublished,
            Execute(intent, publish: () => throw new IOException("Synthetic publication interruption."), store: sourceStore));
        File.SetLastWriteTimeUtc(intent.Destination, DateTime.UtcNow.AddMinutes(-1));
        var token = sourceStore.CurrentResumeToken!;
        if (mode == OwnedWorldResumeModes.ReauthorizeExpiredPrimary) ExpireTicketReplicas();
        var restarted = Restart(targetVersion);
        var resume = new OwnedWorldResumeCoordinator(true, 60, 10, 10, _session, restarted);
        var request = new PrepareOwnedWorldResumeRequest { ResumeToken = token, RecoveryMode = mode };
        var original = resume.PrepareOnMainThread(request);
        Assert.True(original.Success, original.Error?.Message);
        Assert.Equal(mode != OwnedWorldResumeModes.Default, original.Value!.UserConfirmationRequired);

        RewritePrimary(intent.Destination, SavedTick);
        Assert.Equal(BridgeErrorCodes.StaleState, resume.PrepareOnMainThread(request).Error?.Code);
    }

    [WindowsImportTheory]
    [InlineData(OwnedWorldResumeModes.OpenSavedLastExit)]
    [InlineData(OwnedWorldResumeModes.ReauthorizeFixedAutosave0)]
    [InlineData(OwnedWorldResumeModes.ReauthorizeExpiredAutosave0)]
    [InlineData(OwnedWorldResumeModes.ReauthorizePreapprovedExpiredAutosave0)]
    public void InitialTicketDefersAlternateSlotEvenWithExactCompanionPrimary(string mode)
    {
        var intent = NewIntent();
        Assert.Equal(ManagedCopyImportOutcome.Published, Execute(intent));
        var token = _tickets.CurrentResumeToken!;
        if (mode is OwnedWorldResumeModes.ReauthorizeExpiredAutosave0 or OwnedWorldResumeModes.ReauthorizePreapprovedExpiredAutosave0)
            ExpireTicketReplicas();
        var slot = mode == OwnedWorldResumeModes.OpenSavedLastExit ? GameSave.LastExit : GameSave.AutoSave0;
        var slotPath = GameSave.SavePath(slot);
        File.Copy(intent.Destination, slotPath);
        RewritePrimary(slotPath, SavedTick + 1);
        var request = new PrepareOwnedWorldResumeRequest
        {
            ResumeToken = token, RecoveryMode = mode,
            MinimumRecoveryGameTick = SavedTick + 1, ExpectedRecoveryGameTick = SavedTick + 1,
        };
        var resume = new OwnedWorldResumeCoordinator(true, 60, 10, 10, _session, Restart());
        Assert.Contains("cannot establish lineage", resume.PrepareOnMainThread(request).Error?.Message);
        RewritePrimary(intent.Destination, SavedTick);
        Assert.Contains("cannot establish lineage", resume.PrepareOnMainThread(request).Error?.Message);
    }

    [WindowsImportFact]
    public void ProgressLossConfirmationCannotAdmitPreImportTick()
    {
        var intent = NewIntent();
        Assert.Equal(ManagedCopyImportOutcome.Published, Execute(intent));
        RewritePrimary(intent.Destination, SavedTick - 1);
        var resume = new OwnedWorldResumeCoordinator(true, 60, 10, 10, _session, Restart());
        var result = resume.PrepareOnMainThread(new PrepareOwnedWorldResumeRequest
        {
            ResumeToken = _tickets.CurrentResumeToken!, RecoveryMode = OwnedWorldResumeModes.OpenSavedPrimary,
            AcceptUnstoredProgressLoss = true, MinimumRecoveryGameTick = SavedTick, ExpectedRecoveryGameTick = SavedTick - 1,
        });
        Assert.Equal(BridgeErrorCodes.StaleState, result.Error?.Code);
    }

    [WindowsImportTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterSavedPrimaryCanOpenPausedWithOrWithoutHealthyTicketRenewal(bool failRenewal)
    {
        var intent = NewIntent();
        Assert.Equal(ManagedCopyImportOutcome.Published, Execute(intent));
        var initialToken = _tickets.CurrentResumeToken!;
        Assert.True(_tickets.TryGetActiveTicket(initialToken, out var initial, out _));
        var laterTick = SavedTick + 20;
        RewritePrimary(intent.Destination, laterTick);
        if (failRenewal)
        {
            File.WriteAllText(Path.Combine(Runtime, ".test-only-fail-secure-write"), "");
            File.WriteAllText(Path.Combine(Handoff, ".test-only-fail-secure-write"), "");
            Assert.Throws<IOException>(() => _tickets.ArmFromHealthySavedOwnedSession(intent.CopyName,
                intent.SessionId, intent.PlanetId, laterTick, initial!.GameplayJournalCheckpoint!));
        }
        else
            _tickets.ArmFromHealthySavedOwnedSession(intent.CopyName, intent.SessionId, intent.PlanetId,
                laterTick, initial!.GameplayJournalCheckpoint!);

        var restarted = Restart();
        var token = restarted.CurrentResumeToken!;
        Assert.Equal(failRenewal, token == initialToken);
        Assert.True(restarted.TryGetActiveTicket(token, out var current, out _));
        Assert.Equal(failRenewal ? intent.ActionId : null, current!.ManagedCopyImportActionId);
        Assert.Equal(failRenewal ? SavedTick : laterTick, current.MinimumGameTick);
        Assert.Equal(SavedTick, current.GameplayJournalCheckpoint!.TrackingStartedAtGameTick);
        var resume = new OwnedWorldResumeCoordinator(true, 60, 10, 10, _session, restarted);
        var opened = resume.PrepareOnMainThread(new PrepareOwnedWorldResumeRequest
        {
            ResumeToken = token, RecoveryMode = OwnedWorldResumeModes.OpenSavedPrimary,
        });
        Assert.True(opened.Success, opened.Error?.Message);
        Assert.True(opened.Value!.OpensSavedWorldOnly);
        Assert.True(opened.Value.UserConfirmationRequired);
        Assert.Equal(laterTick, opened.Value.CandidateGameTick);
        if (failRenewal)
            Assert.Equal(BridgeErrorCodes.StaleState, resume.PrepareOnMainThread(new() { ResumeToken = token }).Error?.Code);
        else
            Assert.False(restarted.TryGetActiveTicket(initialToken, out _, out _));
    }

    private static void RewritePrimary(string path, long tick)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Write);
        using var writer = new BinaryWriter(file);
        file.Position = 36;
        writer.Write(tick);
        file.Position = file.Length - 1;
        writer.Write((byte)125);
    }

    private void ExpireTicketReplicas()
    {
        foreach (var directory in new[] { Runtime, Handoff })
        {
            var path = Path.Combine(directory, "owned-world-resume.json");
            var ticket = PluginJson.Deserialize<OwnedWorldResumeTicket>(File.ReadAllText(path))!;
            ticket.IssuedAtUtc = DateTimeOffset.UtcNow.Date.AddDays(-2);
            ticket.ExpiresAtUtc = ticket.IssuedAtUtc.AddDays(1);
            File.WriteAllText(path, PluginJson.Serialize(ticket));
        }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"version\":1,\"stage\":\"native_pending\"}")]
    public void IncompleteOrMalformedFenceBlocksNewImportsAndRecovery(string contents)
    {
        File.WriteAllText(PendingPath, contents);
        AssertUnreadableFence();
    }

    [Fact]
    public void LockedOrUnreadableFenceIsNeverTreatedAsAbsent()
    {
        using var locked = new FileStream(PendingPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        locked.WriteByte(125);
        locked.Flush();
        AssertUnreadableFence();
    }

    [WindowsImportFact]
    public void OriginalReplayAfterRestartUsesSameActionAndConflictsCannotSave()
    {
        _writer.Fault = "false-after";
        var coordinator = Coordinator();
        var request = Confirm(coordinator);
        var accepted = coordinator.CommitOnMainThread(_session.SessionId, request).Value!;
        Assert.Equal(NormalActionStates.OutcomeUnknown, accepted.State);
        _session.BindImportTicketStore(Restart());
        coordinator = Coordinator();
        Assert.True(coordinator.TryGetActionResultOnMainThread(accepted.ActionId, out var original));
        Assert.Equal(NormalActionStates.OutcomeUnknown, original!.State);
        var replay = coordinator.CommitOnMainThread(_session.SessionId, request).Value!;
        Assert.Equal(accepted.ActionId, replay.ActionId);
        Assert.True(replay.IdempotentReplay);
        request.PlanToken = "conflicting";
        Assert.Equal(BridgeErrorCodes.IdempotencyConflict, coordinator.CommitOnMainThread(_session.SessionId, request).Error?.Code);
        request.IdempotencyKey = Guid.NewGuid().ToString("D");
        Assert.Equal(BridgeErrorCodes.ActionOutcomeUnknown, coordinator.CommitOnMainThread(_session.SessionId, request).Error?.Code);
        Assert.Equal(1, _writer.Calls);
    }

    private void AssertUnreadableFence()
    {
        var restarted = Restart();
        Assert.NotNull(restarted.ManagedCopyImports.Blocker);
        Assert.Null(restarted.ManagedCopyImports.Pending);
        Assert.False(restarted.ManagedCopyImports.AllowsSavedPrimaryOpen("unrelated-protected-primary"));
        _session.BindImportTicketStore(restarted);
        Assert.Equal(BridgeErrorCodes.ActionOutcomeUnknown,
            Coordinator().PrepareOnMainThread(_session.SessionId, new() { ExpectedRevision = _session.Revision }).Error?.Code);
        Assert.Equal(0, _writer.Calls);
    }

    private UserSaveImportCoordinator Coordinator(Func<string, long, OwnedWorldGameplayJournalCheckpoint>? attach = null) =>
        new(true, true, 60, 10, 10, _session, (copy, tick) => () => (attach ?? AttachJournal)(copy, tick));

    private static ActionResultSnapshot FinishImport(UserSaveImportCoordinator coordinator, string actionId)
    {
        ActionResultSnapshot? result = null;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            coordinator.UpdateOnMainThread();
            return coordinator.TryGetActionResultOnMainThread(actionId, out result) && result!.Terminal;
        }, TimeSpan.FromSeconds(15)));
        return result!;
    }

    private CommitUserSaveImportRequest Confirm(UserSaveImportCoordinator coordinator)
    {
        var prepared = coordinator.PrepareOnMainThread(_session.SessionId, new() { ExpectedRevision = _session.Revision });
        Assert.True(prepared.Success);
        return new CommitUserSaveImportRequest
        {
            PlanToken = prepared.Value!.PlanToken,
            IdempotencyKey = Guid.NewGuid().ToString("D"),
            UserConfirmedInConversation = true,
            AcknowledgeOriginalSaveRemainsUnchanged = true,
            AcknowledgeJournalStartsAtImport = true,
        };
    }

    private OwnedWorldResumeTicketStore Restart(string version = GameVersion) =>
        new(Runtime, Handoff, "synthetic-import", version, new ManualLogSource());

    private ManagedCopyImportIntent NewIntent()
    {
        var copy = SpherewrightSaveNameFactory.CreateImportedWorldName(DateTimeOffset.UnixEpoch, Guid.NewGuid());
        return new ManagedCopyImportIntent
        {
            ActionId = Guid.NewGuid().ToString("D"), IdempotencyKey = Guid.NewGuid().ToString("D"),
            RequestFingerprint = CanonicalStateHash.Combine("synthetic-request"),
            SessionId = _session.SessionId!, Revision = _session.Revision, PlanetId = 201,
            SourceIdentity = GameplayJournalIdentity.HashOwnedSaveIdentity(SourceName),
            ObservedWorld = CanonicalStateHash.Combine("synthetic-world"),
            Destination = Path.Combine(Saves, copy + ".dsv"), CopyName = copy,
            SavedTick = SavedTick, GameVersion = GameVersion, Peaceful = true, Sandbox = false,
        };
    }

    private ManagedCopyImportOutcome Execute(ManagedCopyImportIntent intent, Func<bool, bool>? matches = null,
        Func<OwnedWorldGameplayJournalCheckpoint>? attach = null, Func<OwnedWorldGameplayJournalCheckpoint, string>? arm = null,
        Action? publish = null, ExclusiveWriter? writer = null, OwnedWorldResumeTicketStore? store = null)
    {
        var liveName = SourceName;
        store ??= _tickets;
        var verifier = _checkpointStore.GetCheckpointVerifier(Saves, out _)!;
        var outcome = ManagedCopyImport.Start(store.ManagedCopyImports, writer ?? _writer, verifier, intent,
            matches ?? (copy => liveName == (copy ? intent.CopyName : SourceName)), () => liveName = intent.CopyName,
            () => attach ?? (() => AttachJournal(intent.CopyName, intent.SavedTick, intent.GameVersion)),
            arm ?? (checkpoint => store.ArmFromManagedCopyImport(intent, checkpoint)),
            publish ?? (() => _session.IsCurrentSessionOwned = true), out var verification, out _);
        if (verification is null) return outcome;
        using (verification)
        {
            Assert.True(SpinWait.SpinUntil(() => verification.Completion.IsCompleted, TimeSpan.FromSeconds(15)));
            return verification.FinishOnMainThread(out _);
        }
    }

    private OwnedWorldGameplayJournalCheckpoint AttachJournal(string copy, long tick) => AttachJournal(copy, tick, GameVersion);

    private OwnedWorldGameplayJournalCheckpoint AttachJournal(string copy, long tick, string version, int? historicalItem = null)
    {
        var id = GameplayJournalIdentity.HashOwnedSaveIdentity(copy);
        var directory = Directory.CreateDirectory(Path.Combine(Runtime, "journals")).FullName;
        var document = new GameplayJournalDocument
        {
            Version = 1, JournalId = id, OwnedSaveIdentityHash = id, GameVersion = version,
            TrackingMode = GameplayJournalTrackingModes.AttachedExistingSave, TrackingStartedAtGameTick = tick,
        };
        if (historicalItem.HasValue) document.HistoricalProductionLineItemIds.Add(historicalItem.Value);
        WindowsCurrentUserSecurity.WriteSecureNewFile(Path.Combine(directory, $"gameplay-{id}.json"),
            System.Text.Encoding.UTF8.GetBytes(PluginJson.Serialize(document)));
        return new OwnedWorldGameplayJournalCheckpoint
        {
            Version = OwnedWorldGameplayJournalCheckpoint.CurrentVersion, JournalId = id,
            TrackingMode = document.TrackingMode, TrackingStartedAtGameTick = tick,
        };
    }

    public void Dispose()
    {
        _session.Dispose();
        GameMain.data = _previousWorld;
        GameMain.gameTick = _previousTick;
        GameSave.Root = _previousRoot;
        Directory.Delete(_root, recursive: true);
    }

    private sealed class WindowsImportFactAttribute : FactAttribute
    {
        public WindowsImportFactAttribute() => Skip = WindowsImportSkip;
    }

    private sealed class WindowsImportTheoryAttribute : TheoryAttribute
    {
        public WindowsImportTheoryAttribute() => Skip = WindowsImportSkip;
    }

    private static string? WindowsImportSkip => OperatingSystem.IsWindows()
        ? null : "The shared import verifier requires Windows file-sharing and directory-handle semantics.";

    private sealed class ExclusiveWriter(string root) : IManagedCopyWriter
    {
        public string SaveRoot { get; } = root;
        internal int Calls { get; private set; }
        internal string? Fault { get; set; }
        internal int NativeBuild { get; set; } = 29151;
        internal long Length { get; set; }
        internal FileStream? HeldHandle { get; private set; }
        internal Action<string>? BeforeEntry { get; set; }

        public FileStream? Save(string exactDestination, Action selectCopyIdentity)
        {
            Calls++;
            BeforeEntry?.Invoke(exactDestination);
            if (Fault == "false-before") return null;
            if (Fault == "throw-before") throw new IOException("Synthetic native failure before mutation.");
            if (Fault == "occupied-at-create") File.WriteAllText(exactDestination, "synthetic conflicting writer");
            if (Fault != "wrong-live-name") selectCopyIdentity();
            var path = Fault == "substitution" ? Path.Combine(SaveRoot, "substitute.dsv") : exactDestination;
            var copyName = Path.GetFileNameWithoutExtension(exactDestination);
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            HeldHandle = file;
            try
            {
                using var prefix = Fault == "wrong-version"
                    ? OwnedSavePrefixReaderTests.Fixture(identity: copyName)
                    : OwnedSavePrefixReaderTests.Fixture(identity: Fault == "wrong-identity" ? SourceName : copyName,
                        sandbox: Fault == "wrong-sandbox", versionPatch: 35, versionBuild: NativeBuild, patch: 23, gameDescVersion: 10);
                prefix.CopyTo(file);
                if (Length != 0)
                {
                    file.SetLength(Length);
                    file.Position = 6;
                    using var header = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true);
                    header.Write(Length);
                }
                if (Fault == "wrong-tick") { file.Position = 36; file.WriteByte(0); }
                if (Fault == "non-peaceful") { file.Position = 19; file.WriteByte(0); }
                if (Fault == "malformed") file.SetLength(4);
                if (Fault == "oversize") file.SetLength(LargeSaveVerificationWorker.MaximumFileBytes + 1);
                file.Flush(true);
                if (Fault is "false-after" or "closed-handle") file.Dispose();
                if (Fault == "throw-after") throw new IOException("Synthetic native failure after mutation.");
                return Fault == "false-after" ? null : file;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
    }
}
