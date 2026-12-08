using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Journals;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

internal sealed class UserSaveImportCoordinator
{
    private const string ConfirmationPrompt =
        "Please confirm in this conversation: import the currently loaded world as a new Spherewright-managed copy. "
        + "The original save will not be overwritten, renamed, or deleted. "
        + "The gameplay journal begins at the import point and will not reconstruct earlier first-time events. Shall I continue?";

    private readonly bool _enabled;
    private readonly bool _writesConfigured;
    private readonly GameSessionTracker _sessions;
    private readonly Func<string, long, Func<OwnedWorldGameplayJournalCheckpoint>> _captureJournal;
    private readonly PreparedPlanStore<UserSaveImportPlanPayload> _plans;
    private readonly IdempotencyCache<UserSaveImportResult> _idempotency;
    private readonly Dictionary<string, ActionResultSnapshot> _actions =
        new Dictionary<string, ActionResultSnapshot>(StringComparer.Ordinal);
    private (ManagedCopyImport.Verification Verification, ActionResultSnapshot Action, UserSaveImportResult Result)? _pending;

    public UserSaveImportCoordinator(
        bool enabled,
        bool writesConfigured,
        int planLifetimeSeconds,
        int idempotencyRetentionMinutes,
        int idempotencyCapacity,
        GameSessionTracker sessions,
        Func<string, long, Func<OwnedWorldGameplayJournalCheckpoint>> captureJournal)
    {
        _enabled = enabled;
        _writesConfigured = writesConfigured;
        _sessions = sessions;
        _captureJournal = captureJournal;
        _plans = new PreparedPlanStore<UserSaveImportPlanPayload>(
            TimeSpan.FromSeconds(planLifetimeSeconds),
            8);
        _idempotency = new IdempotencyCache<UserSaveImportResult>(
            idempotencyCapacity,
            TimeSpan.FromMinutes(idempotencyRetentionMinutes));
    }

    public GameCallResult<PreparedUserSaveImportPlan> PrepareOnMainThread(
        string? requestedSessionId,
        PrepareUserSaveImportRequest request)
    {
        if (!_enabled)
        {
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.ActionRejected,
                "User-save import is disabled by configuration.",
                false,
                "Set Safety.AllowUserSaveImport to true and restart DSP before preparing an import."));
        }

        if (!_writesConfigured)
        {
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.WritesDisabled,
                "User-save import is blocked because Safety.AllowWrites is false.",
                false,
                "Enable writes and restart DSP before preparing an import."));
        }

        if (_sessions.GetCheckpointCreationBlocker(CheckpointCreationOperation.ManagedCopyImport) is { } creationBlocker)
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(creationBlocker);
        if (_sessions.ManagedCopyImports.Blocker is { } blocker)
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(ImportFenceError(blocker));

        if (!_sessions.TryGetCurrentUnownedImportCandidateOnMainThread(
                requestedSessionId,
                out var candidateData,
                out var candidateRejection)
            || candidateData is null)
        {
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.SessionNotOwned,
                candidateRejection,
                true,
                "Manually load the intended save, read its restricted session state, and prepare the exact session."));
        }

        if (string.Equals(_sessions.WriteHealth, WriteHealthStates.Quarantined, StringComparison.Ordinal))
        {
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.WriteSubsystemQuarantined,
                "The current session is quarantined.",
                false,
                "Inspect the retained action before preparing an import."));
        }

        if (request.ExpectedRevision != _sessions.Revision)
        {
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.StaleRevision,
                "The unowned session revision changed after it was inspected.",
                true,
                "Read restricted session state and prepare a fresh plan for its exact revision."));
        }

        var observedWorld = GameSessionTracker.ObserveImportWorld(candidateData);
        if (observedWorld is null)
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.StaleState, "The original loaded-world identity is unavailable.", false,
                "Read the restricted session again after its exact world is ready."));

        var generatedSaveName = SpherewrightSaveNameFactory.CreateImportedWorldName(
            DateTimeOffset.UtcNow,
            Guid.NewGuid());
        var payload = new UserSaveImportPlanPayload(
            requestedSessionId!,
            request.ExpectedRevision,
            candidateData,
            observedWorld,
            generatedSaveName);
        PreparedPlan<UserSaveImportPlanPayload> plan;
        try
        {
            plan = _plans.Add(payload.Fingerprint, payload);
        }
        catch (InvalidOperationException)
        {
            return GameCallResult<PreparedUserSaveImportPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.ServerBusy,
                "Too many unconsumed save-import plans are active.",
                true,
                "Wait for existing plans to expire, then prepare this exact loaded session again."));
        }

        var result = new PreparedUserSaveImportPlan
        {
            Prepared = true,
            PlanToken = plan.Token,
            ExpiresAtUtc = plan.ExpiresAtUtc,
            ExpectedRevision = request.ExpectedRevision,
            OriginalSavePreserved = true,
            JournalTrackingMode = GameplayJournalTrackingModes.AttachedExistingSave,
            HistoricalCoverageComplete = false,
            UserConfirmationRequired = true,
            ConfirmationPrompt = ConfirmationPrompt,
            CommitAllowedNow = false,
            CommitBlockers = new List<WriteBlocker>
            {
                new WriteBlocker
                {
                    Code = BridgeErrorCodes.UserConfirmationRequired,
                    Message = "A subsequent explicit confirmation from the user in the current conversation is required.",
                },
            },
            CompletionCondition = "After subsequent explicit confirmation, an exclusive native save must produce the exact held copy. Ownership follows durable lineage, the import-point journal baseline and protected restart ticket.",
        };
        if (!_sessions.ManagedCopyWriterAvailable)
            result.CommitBlockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.ActionRejected,
                Message = GameSessionTracker.ManagedCopyWriterUnavailable,
            });
        return GameCallResult<PreparedUserSaveImportPlan>.Succeeded(result);
    }

    public GameCallResult<UserSaveImportResult> CommitOnMainThread(
        string? requestedSessionId,
        CommitUserSaveImportRequest request)
    {
        if (!Guid.TryParse(request.IdempotencyKey, out _))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.InvalidRequest,
                "A UUID idempotency key is required.",
                false,
                "Generate one UUID and reuse it for retries of this exact import commit."));
        }

        if (string.IsNullOrWhiteSpace(requestedSessionId))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.StaleSession,
                "The import commit requires the exact prepared session ID.",
                true,
                "Read restricted session state and repeat the confirmation flow for that exact session."));
        }

        var fingerprint = CanonicalStateHash.Combine(
            "commit-user-save-import",
            requestedSessionId,
            request.PlanToken);
        if (_idempotency.TryGet(
            requestedSessionId!,
            request.IdempotencyKey,
            fingerprint,
            out var replay,
            out var conflict))
        {
            return GameCallResult<UserSaveImportResult>.Succeeded(CloneAsReplay(replay!));
        }

        if (conflict)
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyConflict,
                "The idempotency key is already bound to another save-import request.",
                false,
                "Reuse it only for the original import commit."));
        }

        if (_sessions.ManagedCopyImports.Pending?.Intent is { } original
            && original.SessionId == requestedSessionId && original.IdempotencyKey == request.IdempotencyKey)
        {
            if (original.RequestFingerprint != fingerprint)
                return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                    BridgeErrorCodes.IdempotencyConflict, "The key is bound to the original pending import.", false,
                    "Use the original action and request for reconciliation."));
            return GameCallResult<UserSaveImportResult>.Succeeded(new UserSaveImportResult
            {
                Accepted = true,
                IdempotentReplay = true,
                ActionId = original.ActionId,
                State = NormalActionStates.OutcomeUnknown,
                OriginalSavePreserved = true,
                JournalTrackingMode = GameplayJournalTrackingModes.AttachedExistingSave,
                HistoricalCoverageComplete = false,
            });
        }

        if (_sessions.ManagedCopyImports.Blocker is { } blocker)
            return GameCallResult<UserSaveImportResult>.Failed(ImportFenceError(blocker));

        if (!_enabled)
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.ActionRejected,
                "User-save import is disabled by configuration.",
                false,
                "Enable it, restart DSP, and repeat the explicit conversation-confirmation flow."));
        }

        if (!_writesConfigured)
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.WritesDisabled,
                "User-save import is blocked because Safety.AllowWrites is false.",
                false,
                "Enable writes, restart DSP, and repeat the explicit conversation-confirmation flow."));
        }

        if (string.Equals(_sessions.WriteHealth, WriteHealthStates.Quarantined, StringComparison.Ordinal))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.WriteSubsystemQuarantined,
                "The current session is quarantined.",
                false,
                "Inspect the retained action before preparing an import."));
        }

        if (_sessions.GetCheckpointCreationBlocker(CheckpointCreationOperation.ManagedCopyImport) is { } creationBlocker)
            return GameCallResult<UserSaveImportResult>.Failed(creationBlocker);

        if (!_idempotency.HasCapacity(requestedSessionId!))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyCapacityExceeded,
                "The idempotency cache has no capacity for another import action.",
                false,
                "Restart the Plugin before preparing another import; no save was attempted."));
        }

        if (!_plans.TryGet(request.PlanToken, out var preparedPlan, out var preparedPlanExpired)
            || preparedPlan is null)
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                preparedPlanExpired ? BridgeErrorCodes.PlanExpired : BridgeErrorCodes.PlanNotFound,
                preparedPlanExpired ? "The save-import plan expired." : "The save-import plan was not found or was already consumed.",
                true,
                "Prepare a fresh import plan and obtain a new explicit confirmation in the conversation."));
        }

        if (!string.Equals(preparedPlan.Payload.SessionId, requestedSessionId, StringComparison.Ordinal))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.StaleSession,
                "The import plan belongs to another loaded-world session.",
                false,
                "Do not reuse the plan; prepare and confirm the current loaded session."));
        }

        if (!UserSaveImportConfirmationPolicy.IsCommitDeclared(
                request.UserConfirmedInConversation,
                request.AcknowledgeOriginalSaveRemainsUnchanged,
                request.AcknowledgeJournalStartsAtImport))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.UserConfirmationRequired,
                "The import requires a subsequent explicit user confirmation in the current conversation plus both boundary acknowledgements.",
                false,
                ConfirmationPrompt));
        }

        if (!_sessions.ManagedCopyWriterAvailable)
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.ActionRejected, GameSessionTracker.ManagedCopyWriterUnavailable, false,
                "Retain the original save and use a build with a qualified native writer."));

        if (!_plans.TryTake(request.PlanToken, out var plan, out var expired) || plan is null)
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                expired ? BridgeErrorCodes.PlanExpired : BridgeErrorCodes.PlanNotFound,
                expired ? "The save-import plan expired." : "The save-import plan was already consumed.",
                true,
                "Prepare a fresh import plan and obtain a new explicit confirmation in the conversation."));
        }

        var payload = plan.Payload;
        var readinessError = ValidateConfirmedWorldOnMainThread(
            payload.SessionId,
            payload.Revision,
            payload.Data,
            payload.ObservedWorld);
        if (readinessError is not null)
        {
            return GameCallResult<UserSaveImportResult>.Failed(readinessError);
        }

        var planetId = payload.Data.localPlanet!.id;
        var actionId = Guid.NewGuid().ToString("D");
        var accepted = new UserSaveImportResult
        {
            ActionId = actionId,
            Accepted = true,
            IdempotentReplay = false,
            State = NormalActionStates.Executing,
            OriginalSavePreserved = true,
            JournalTrackingMode = GameplayJournalTrackingModes.AttachedExistingSave,
            HistoricalCoverageComplete = false,
        };
        if (!_idempotency.TryAdd(requestedSessionId!, request.IdempotencyKey, fingerprint, accepted))
        {
            return GameCallResult<UserSaveImportResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyCapacityExceeded,
                "The idempotency cache reached capacity before the save attempt.",
                false,
                "Do not retry with a new key until the Plugin is restarted."));
        }

        var action = new ActionResultSnapshot
        {
            ActionId = actionId,
            ActionKind = NormalActionKinds.UserSaveImport,
            State = NormalActionStates.Executing,
            Terminal = false,
            Succeeded = false,
            SessionId = payload.SessionId,
            PlanetId = planetId,
            IdempotencyKey = request.IdempotencyKey,
            StartedAtGameTick = GameMain.gameTick,
            Message = "The explicitly confirmed normal-save copy is being created and verified.",
        };
        _actions.Add(actionId, action);

        var outcome = _sessions.ImportManagedCopyOnMainThread(
            payload.SessionId,
            payload.Revision,
            payload.Data,
            payload.ObservedWorld,
            payload.GeneratedSaveName,
            actionId,
            request.IdempotencyKey,
            fingerprint,
            _captureJournal,
            out var savedGameTick,
            out var verification,
            out var message);
        if (verification is not null)
        {
            _pending = (verification, action, accepted);
            action.Message = message;
        }
        else FinishAction(action, accepted, outcome, savedGameTick, message);
        return GameCallResult<UserSaveImportResult>.Succeeded(CloneAsReplay(accepted, false));
    }

    internal void UpdateOnMainThread()
    {
        if (_pending is not { } pending || !pending.Verification.Completion.IsCompleted) return;
        _pending = null;
        using var verification = pending.Verification;
        var outcome = verification.FinishOnMainThread(out var message);
        FinishAction(pending.Action, pending.Result, outcome, verification.SavedTick, message);
    }

    internal void CancelPendingOnMainThread()
    {
        if (_pending is not { } pending) return;
        _pending = null;
        pending.Verification.Dispose();
        FinishAction(pending.Action, pending.Result, ManagedCopyImportOutcome.Unresolved, pending.Verification.SavedTick,
            "The original managed-copy verification was stopped. The protected import remains fenced for reconciliation.");
    }

    private static void FinishAction(ActionResultSnapshot action, UserSaveImportResult accepted,
        ManagedCopyImportOutcome outcome, long savedGameTick, string message)
    {
        var published = outcome == ManagedCopyImportOutcome.Published;
        var completed = published || outcome == ManagedCopyImportOutcome.CompletedUnpublished;
        action.CompletedAtGameTick = GameMain.gameTick;
        action.Terminal = true;
        action.Succeeded = completed;
        action.State = completed
            ? NormalActionStates.Completed
            : outcome == ManagedCopyImportOutcome.Unresolved
                ? NormalActionStates.OutcomeUnknown
                : NormalActionStates.ActionFailed;
        action.Message = message;

        accepted.State = action.State;
        accepted.SessionId = published ? action.SessionId : null;
        accepted.PlanetId = published ? action.PlanetId : null;
        accepted.SavedGameTick = completed ? savedGameTick : null;
    }

    public bool TryGetActionResultOnMainThread(string actionId, out ActionResultSnapshot? result)
    {
        if (_actions.TryGetValue(actionId, out var found))
        {
            result = found;
            return true;
        }

        var pending = _sessions.ManagedCopyImports.Pending;
        var completed = pending?.Intent.ActionId == actionId ? null : _sessions.ManagedCopyImports.FindCompleted(actionId);
        var record = completed ?? (pending?.Intent.ActionId == actionId ? pending : null);
        if (record is null)
        {
            result = null;
            return false;
        }

        result = new ActionResultSnapshot
        {
            ActionId = actionId,
            ActionKind = NormalActionKinds.UserSaveImport,
            State = completed is null ? NormalActionStates.OutcomeUnknown : NormalActionStates.Completed,
            Terminal = true,
            Succeeded = completed is not null,
            SessionId = record.Intent.SessionId,
            PlanetId = record.Intent.PlanetId,
            IdempotencyKey = record.Intent.IdempotencyKey,
            StartedAtGameTick = record.Intent.SavedTick,
            Message = completed is null ? record.Message
                : "Managed-copy import completed durably. Read the current session to verify live ownership or use protected recovery.",
        };
        return true;
    }

    private static BridgeError ImportFenceError(string message) => BridgeError.Create(
        BridgeErrorCodes.ActionOutcomeUnknown, message, false,
        "Preserve the originating action and protected import evidence. Poll the original action and reconcile before retrying.");

    private BridgeError? ValidateConfirmedWorldOnMainThread(
        string sessionId,
        long revision,
        GameData expectedData,
        string observedWorld)
    {
        if (!_sessions.TryGetCurrentUnownedImportCandidateOnMainThread(sessionId, out var currentData, out var rejection)
            || currentData is null
            || !ReferenceEquals(currentData, expectedData))
        {
            return BridgeError.Create(
                BridgeErrorCodes.StaleSession,
                string.IsNullOrWhiteSpace(rejection) ? "The exact prepared loaded world changed." : rejection,
                true,
                "The confirmation cannot cross a loaded-world change; prepare the current session and ask again.");
        }

        if (_sessions.Revision != revision)
        {
            return BridgeError.Create(
                BridgeErrorCodes.StaleRevision,
                "The exact unowned session revision changed after prepare.",
                true,
                "Prepare a fresh plan for the current revision and ask for confirmation again.");
        }

        if (GameSessionTracker.ObserveImportWorld(currentData) != observedWorld)
            return BridgeError.Create(BridgeErrorCodes.StaleState,
                "The prepared source identity or world evidence changed.", false,
                "Read the current session and prepare a fresh import disclosure.");

        if (UnityEngine.Object.FindObjectOfType<GameLoader>() is not null
            || currentData.localPlanet is null
            || currentData.localLoadedPlanetFactory is null)
        {
            return BridgeError.Create(
                BridgeErrorCodes.BridgeNotReady,
                "The confirmed world is loading or has no ready local factory.",
                true,
                "Wait until the world is stable, then prepare and confirm again.");
        }

        var descriptor = currentData.gameDesc;
        if (descriptor is null)
        {
            return BridgeError.Create(
                BridgeErrorCodes.PeacefulModeUnknown,
                "The confirmed world has no readable game descriptor.",
                false,
                "Do not import this world.");
        }

        if (!GameplayModePolicy.AllowsNormalActions(
                descriptorAvailable: true,
                descriptor.isPeaceMode,
                descriptor.isSandboxMode,
                GameMain.sandboxToolsEnabled,
                descriptor.resourceMultiplier))
        {
            return BridgeError.Create(
                BridgeErrorCodes.PeacefulModeRequired,
                "Only a confirmed peaceful world can become Spherewright-owned.",
                false,
                "Load a peaceful world manually, then prepare and confirm it.");
        }

        return null;
    }

    private static UserSaveImportResult CloneAsReplay(UserSaveImportResult result, bool replay = true) =>
        new UserSaveImportResult
        {
            ActionId = result.ActionId,
            Accepted = result.Accepted,
            IdempotentReplay = replay,
            State = result.State,
            SessionId = result.SessionId,
            PlanetId = result.PlanetId,
            SavedGameTick = result.SavedGameTick,
            OriginalSavePreserved = result.OriginalSavePreserved,
            JournalTrackingMode = result.JournalTrackingMode,
            HistoricalCoverageComplete = result.HistoricalCoverageComplete,
        };

    private sealed class UserSaveImportPlanPayload
    {
        public UserSaveImportPlanPayload(
            string sessionId,
            long revision,
            GameData data,
            string observedWorld,
            string generatedSaveName)
        {
            SessionId = sessionId;
            Revision = revision;
            Data = data;
            ObservedWorld = observedWorld;
            GeneratedSaveName = generatedSaveName;
            Fingerprint = CanonicalStateHash.Combine(
                "user-save-import",
                sessionId,
                revision,
                observedWorld,
                generatedSaveName);
        }

        public string SessionId { get; }

        public long Revision { get; }

        public GameData Data { get; }

        public string ObservedWorld { get; }

        public string GeneratedSaveName { get; }

        public string Fingerprint { get; }
    }
}
