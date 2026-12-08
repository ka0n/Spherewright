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
        _session.SetPausedSaveCheckpoints(new FlightCheckpointStore("synthetic-import", GameVersion, new ManualLogSource(), _root));
        GameSave.Root = Saves;
        GameMain.gameTick = SavedTick;
        GameMain.data = new GameData
        {
            gameName = SourceName,
            localPlanet = new FlightStartTestPlanet { id = 201 },
            localLoadedPlanetFactory = new object(),
        };
    }

    [Fact]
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
        Assert.True(coordinator.TryGetActionResultOnMainThread(result.Value!.ActionId, out var action));
        Assert.True(result.Value.State == NormalActionStates.Completed, action!.Message);
        Assert.Equal(SavedTick, result.Value.SavedGameTick);
        Assert.Equal(_session.SessionId, result.Value.SessionId);
        Assert.True(_session.IsCurrentSessionOwned);
        Assert.Equal(9, _session.Revision);
        Assert.Equal(_session.OwnedSaveName, GameMain.data!.gameName);
        Assert.False(File.Exists(PendingPath));
        Assert.Equal(_original, File.ReadAllBytes(OriginalPath));
        Assert.True(coordinator.CommitOnMainThread(_session.SessionId, request).Value!.IdempotentReplay);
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

    [Theory]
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

    [Fact]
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

    [Theory]
    [InlineData("journal", ManagedCopyImportStages.CopyVerified)]
    [InlineData("ticket", ManagedCopyImportStages.JournalReady)]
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
            if (fault == "ticket")
            {
                Directory.CreateDirectory(Path.Combine(Runtime, "owned-world-resume.json"));
                Directory.CreateDirectory(Path.Combine(Handoff, "owned-world-resume.json"));
            }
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
        Assert.Null(restarted.CurrentResumeToken);
        Assert.Null(restarted.ManagedCopyImports.FindCompleted(intent.ActionId));
        Assert.True(File.Exists(intent.Destination));
        Assert.False(_session.IsCurrentSessionOwned);
    }

    [Fact]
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

    [Fact]
    public void FirstProtectedResumeUsesCompletedContentProofAcrossTheTicketTimestampWindow()
    {
        var intent = NewIntent();
        Assert.Equal(ManagedCopyImportOutcome.CompletedUnpublished,
            Execute(intent, publish: () => throw new IOException("Synthetic publication interruption.")));
        File.SetLastWriteTimeUtc(intent.Destination, DateTime.UtcNow.AddMinutes(-1));
        var restarted = Restart();
        var resume = new OwnedWorldResumeCoordinator(true, 60, 10, 10, _session, restarted);
        var request = new PrepareOwnedWorldResumeRequest { ResumeToken = restarted.CurrentResumeToken! };
        Assert.True(resume.PrepareOnMainThread(request).Success);

        using (var substitute = new FileStream(intent.Destination, FileMode.Open, FileAccess.Write))
        {
            substitute.Position = substitute.Length - 1;
            substitute.WriteByte(125);
        }
        Assert.Equal(BridgeErrorCodes.StaleState, resume.PrepareOnMainThread(request).Error?.Code);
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

    [Fact]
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
        new(true, true, 60, 10, 10, _session, attach ?? AttachJournal);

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

    private OwnedWorldResumeTicketStore Restart() => new(Runtime, Handoff, "synthetic-import", GameVersion, new ManualLogSource());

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
        Action? publish = null, ExclusiveWriter? writer = null)
    {
        var liveName = SourceName;
        return ManagedCopyImport.Execute(_tickets.ManagedCopyImports, writer ?? _writer, intent,
            matches ?? (copy => liveName == (copy ? intent.CopyName : SourceName)), () => liveName = intent.CopyName,
            attach ?? (() => AttachJournal(intent.CopyName, intent.SavedTick)),
            arm ?? (checkpoint => _tickets.ArmFromManagedCopyImport(intent, checkpoint)),
            publish ?? (() => _session.IsCurrentSessionOwned = true), out _);
    }

    private OwnedWorldGameplayJournalCheckpoint AttachJournal(string copy, long tick)
    {
        var id = GameplayJournalIdentity.HashOwnedSaveIdentity(copy);
        var directory = Directory.CreateDirectory(Path.Combine(Runtime, "journals")).FullName;
        var document = new GameplayJournalDocument
        {
            Version = 1, JournalId = id, OwnedSaveIdentityHash = id, GameVersion = GameVersion,
            TrackingMode = GameplayJournalTrackingModes.AttachedExistingSave, TrackingStartedAtGameTick = tick,
        };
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

    private sealed class ExclusiveWriter(string root) : IManagedCopyWriter
    {
        public string SaveRoot { get; } = root;
        internal int Calls { get; private set; }
        internal string? Fault { get; set; }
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
            try
            {
                using var prefix = Fault == "wrong-version"
                    ? OwnedSavePrefixReaderTests.Fixture(identity: copyName)
                    : OwnedSavePrefixReaderTests.Fixture(identity: Fault == "wrong-identity" ? SourceName : copyName,
                        sandbox: Fault == "wrong-sandbox", versionPatch: 35, versionBuild: 29151, patch: 23, gameDescVersion: 10);
                prefix.CopyTo(file);
                if (Fault == "wrong-tick") { file.Position = 36; file.WriteByte(0); }
                if (Fault == "non-peaceful") { file.Position = 19; file.WriteByte(0); }
                if (Fault == "malformed") file.SetLength(4);
                if (Fault == "oversize") file.SetLength(OwnedSaveRecoveryLease.MaximumFileBytes + 1);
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
