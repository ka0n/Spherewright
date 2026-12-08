using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Spherewright.Bridge.Core.Abstractions;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.RuntimeDescriptor;
using Spherewright.Plugin.Transport;

namespace Spherewright.Plugin.Game;

internal sealed class FlightCheckpointReloadCoordinator
{
    private const string IdempotencyScope = "reload-flight-checkpoint";
    private readonly bool _writesConfigured;
    private readonly GameSessionTracker _sessions;
    private readonly FlightCheckpointStore _tickets;
    private readonly NormalGameActionCoordinator _normalActions;
    private readonly Func<string, LargeSaveVerificationWorker> _createVerifier;
    private LargeSaveVerificationWorker? _verifier;
    private string? _verificationRoot;
    private readonly PreparedPlanStore<ReloadPlanPayload> _plans;
    private readonly IdempotencyCache<FlightCheckpointReloadResult> _idempotency;
    private readonly Dictionary<string, ReloadAction> _actions =
        new Dictionary<string, ReloadAction>(StringComparer.Ordinal);

    public FlightCheckpointReloadCoordinator(
        bool writesConfigured,
        int planLifetimeSeconds,
        int idempotencyRetentionMinutes,
        int idempotencyCapacity,
        GameSessionTracker sessions,
        FlightCheckpointStore tickets,
        NormalGameActionCoordinator normalActions,
        Func<string, LargeSaveVerificationWorker>? createVerifier = null)
    {
        _writesConfigured = writesConfigured;
        _sessions = sessions;
        _tickets = tickets;
        _normalActions = normalActions;
        _createVerifier = createVerifier ?? (root =>
            LargeSaveVerificationWorker.ForGeneratedSlots(root, FlightCheckpointStore.GeneratedCheckpointPrefix));
        _plans = new PreparedPlanStore<ReloadPlanPayload>(TimeSpan.FromSeconds(planLifetimeSeconds), 4);
        _idempotency = new IdempotencyCache<FlightCheckpointReloadResult>(
            idempotencyCapacity,
            TimeSpan.FromMinutes(idempotencyRetentionMinutes));
        _normalActions.SetCheckpointReturnRecoveryPump(PumpReturnOnlyRecoveryOnMainThread);
    }

    // The Native observer and ordinary Host Update advance the ORIGINAL load;
    // neither issues another StartGame nor depends on a client polling cadence.
    private void PumpReturnOnlyRecoveryOnMainThread()
    {
        foreach (var action in _actions.Values.Where(a => a.ReturnOnlyTask is not null
            && a.CompletedSnapshot is null && a.DispatchEntered).ToArray())
            TryGetActionResultOnMainThread(action.ActionId, out _);
    }

    public Task<GameCallResult<PreparedFlightCheckpointReloadPlan>> PrepareAsync(
        BoundedMainThreadDispatcher dispatcher, PrepareFlightCheckpointReloadRequest request, TimeSpan timeout,
        CancellationToken cancellation) =>
        VerifyAndDispatchAsync<PreparedFlightCheckpointReloadPlan>(dispatcher, timeout, cancellation, () =>
        {
            var verification = request.ReturnOnlyTask is null ? CaptureVerification(request.ReloadToken) : null;
            return verification is null ? (null, PrepareOnMainThread(request))
                : (verification.Value, verification.Error is { } error
                    ? GameCallResult<PreparedFlightCheckpointReloadPlan>.Failed(error) : null);
        }, proof => PrepareOnMainThread(request, proof));

    public Task<GameCallResult<FlightCheckpointReloadResult>> CommitAsync(
        BoundedMainThreadDispatcher dispatcher, CommitFlightCheckpointReloadRequest request, TimeSpan timeout,
        CancellationToken cancellation) =>
        VerifyAndDispatchAsync<FlightCheckpointReloadResult>(dispatcher, timeout, cancellation, () =>
        {
            // Replay, conflicts, and write/capacity refusals use the original path without touching the file.
            if (!_writesConfigured || !Guid.TryParse(request.IdempotencyKey, out _)
                || _idempotency.TryGet(IdempotencyScope, request.IdempotencyKey, CommitFingerprint(request), out _, out var conflict)
                || conflict || !_idempotency.HasCapacity(IdempotencyScope))
                return (null, CommitOnMainThread(request));

            if (!_plans.TryGet(request.PlanToken, out var plan, out var expired) || plan is null)
                return (null, PlanUnavailable(expired));

            var verification = plan.Payload.ReturnOnlyTask is null
                ? CaptureVerification(plan.Payload.Ticket.ReloadToken) : null;
            return verification is null ? (null, CommitOnMainThread(request))
                : (verification.Value, verification.Error is { } error
                    ? GameCallResult<FlightCheckpointReloadResult>.Failed(error) : null);
        }, proof => CommitOnMainThread(request, proof));

    private async Task<GameCallResult<T>> VerifyAndDispatchAsync<T>(
        BoundedMainThreadDispatcher dispatcher, TimeSpan timeout, CancellationToken cancellation,
        Func<(CheckpointVerification? Verification, GameCallResult<T>? Immediate)> capture,
        Func<CheckpointVerification, GameCallResult<T>> finish)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            if (!dispatcher.TryEnqueue(() =>
            {
                token.ThrowIfCancellationRequested();
                return capture();
            }, out var selected))
                return QueueFull();

            await AwaitPhase(selected, token).ConfigureAwait(false);
            var (verification, immediate) = await selected.ConfigureAwait(false);
            if (verification is null) return immediate!;

            var age = timeout < LargeSaveVerificationWorker.MaximumAge ? timeout : LargeSaveVerificationWorker.MaximumAge;
            LargeSaveVerificationWorker.Request? started;
            try
            {
                started = verification.Worker.TryStart(verification.Slot, verification.Identity,
                    verification.Tick, verification.Fingerprint, token, age);
            }
            catch (Exception exception) when (IsVerificationFailure(exception))
            {
                return GameCallResult<T>.Failed(CheckpointEvidenceUnavailable());
            }
            using var request = started;
            if (request is null)
                return GameCallResult<T>.Failed(BridgeError.Create(BridgeErrorCodes.ServerBusy,
                    "The checkpoint verifier is busy.", true, "Wait for the current verification or lease to finish."));

            verification.Request = request;
            try
            {
                await AwaitPhase(request.Completion, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (IsVerificationFailure(exception))
            {
                return GameCallResult<T>.Failed(CheckpointEvidenceUnavailable());
            }
            if (!dispatcher.TryEnqueue(() =>
            {
                token.ThrowIfCancellationRequested();
                return finish(verification);
            }, out var completed))
                return QueueFull();

            await AwaitPhase(completed, token).ConfigureAwait(false);
            return await completed.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return GameCallResult<T>.Failed(BridgeError.Create(BridgeErrorCodes.RequestTimeout,
                "The checkpoint request expired.", true,
                "For a commit, reconcile only the original plan and idempotency key before any new request."));
        }

        GameCallResult<T> QueueFull() => GameCallResult<T>.Failed(BridgeError.Create(BridgeErrorCodes.QueueFull,
            "The Unity main-thread request queue is full.", true, "Wait for DSP to process pending requests."));
    }

    private static bool IsVerificationFailure(Exception exception) =>
        exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException
        || exception is ArgumentException || exception is NotSupportedException
        || exception is System.Security.SecurityException || exception is CryptographicException;

    private static async Task AwaitPhase(Task task, CancellationToken cancellation)
    {
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Register(() => cancelled.TrySetResult(true));
        if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
        {
            // Observe a late filesystem or dispatcher failure. Cancellation cannot interrupt synchronous I/O.
            _ = task.ContinueWith(faulted => { _ = faulted.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellation.ThrowIfCancellationRequested();
        }
        await task.ConfigureAwait(false);
    }

    private GameCallResult<CheckpointVerification>? CaptureVerification(string reloadToken)
    {
        if (!_tickets.TryGetActiveTicket(reloadToken, out var ticket, out _) || ticket is null
            || ticket.VoyagerJourneyId is not null || !Guid.TryParseExact(ticket.CheckpointId, "N", out _)
            || ticket.CheckpointSaveName != FlightCheckpointStore.GeneratedCheckpointPrefix + ticket.CheckpointId
            || !LargeSaveVerificationWorker.IsCanonicalRecoveryFingerprint(ticket.CheckpointFileFingerprint))
            return null;

        var path = Path.GetFullPath(GameSave.SavePath(ticket.CheckpointSaveName));
        var slot = Path.GetFileName(path);
        if (slot != ticket.CheckpointSaveName + ".dsv") return null;
        var root = Path.GetDirectoryName(path)!;
        if (_verifier is null)
        {
            try { _verifier = _createVerifier(root); }
            catch (Exception exception) when (exception is ArgumentException || exception is NotSupportedException)
            {
                return null; // Keep the existing bounded reader on unsupported roots and platforms.
            }
            _verificationRoot = root;
        }
        if (!string.Equals(root, _verificationRoot, StringComparison.OrdinalIgnoreCase))
            return GameCallResult<CheckpointVerification>.Failed(BridgeError.Create(BridgeErrorCodes.StaleState,
                "The checkpoint save root changed after verifier initialization.", false,
                "Reconcile any outstanding requests and reinitialize the checkpoint coordinator before using the changed root."));

        return GameCallResult<CheckpointVerification>.Succeeded(
            new CheckpointVerification(_verifier, slot, ticket, VerificationBinding(ticket, path, _sessions.CaptureOnMainThread())));
    }

    private string VerificationBinding(FlightCheckpointTicket ticket, string path, SessionState session)
    {
        return CanonicalStateHash.Combine("checkpoint-verification", PluginJson.Serialize(ticket), path,
            _sessions.CheckpointVerificationGeneration, session.GameLoaded, session.SessionId, session.Revision, session.OwnedBySpherewright, session.SaveName,
            session.GameVersion, session.LocalPlanetId, session.PeacefulMode, session.WriteHealth, session.WriteQuarantineActionId);
    }

    private OwnedSaveRecoveryLease? TakeVerifiedLease(FlightCheckpointTicket ticket, CheckpointVerification proof)
    {
        // Capture can process a pending save. Compare primary coverage after this last session capture,
        // as the synchronous final open does.
        var session = _sessions.CaptureOnMainThread();
        if (!_tickets.TryGetActiveTicket(ticket.ReloadToken, out var current, out _) || current is null
            || proof.Binding != VerificationBinding(current, Path.GetFullPath(GameSave.SavePath(current.CheckpointSaveName)), session))
            return null;
        var lease = proof.Request!.Take(_ => true);
        if (lease is null || _tickets.MatchesCheckpointLease(current, lease)) return lease;
        lease.Dispose();
        return null;
    }

    private static string CommitFingerprint(CommitFlightCheckpointReloadRequest request) =>
        "commit-reload-flight-checkpoint|" + request.PlanToken + "|" + request.UserConfirmedInConversation;

    private static GameCallResult<FlightCheckpointReloadResult> PlanUnavailable(bool expired) =>
        GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
            expired ? BridgeErrorCodes.PlanExpired : BridgeErrorCodes.PlanNotFound,
            expired ? "The flight-checkpoint reload plan expired." : "The flight-checkpoint reload plan was not found or was already consumed.",
            true, "Prepare the same exact checkpoint again and commit it once."));

    private static BridgeError CheckpointEvidenceUnavailable() => BridgeError.Create(BridgeErrorCodes.StaleState,
        "The exact pre-flight save or its current verification context could not be verified.", true,
        "Inspect the exact checkpoint and prepare it again once its protected evidence is available.");

    private sealed class CheckpointVerification
    {
        public CheckpointVerification(LargeSaveVerificationWorker worker, string slot, FlightCheckpointTicket ticket, string binding)
        {
            Worker = worker;
            Slot = slot;
            Identity = ticket.OwnedSaveName;
            Tick = ticket.SavedGameTick;
            Fingerprint = ticket.CheckpointFileFingerprint;
            Binding = binding;
        }

        public LargeSaveVerificationWorker Worker { get; }
        public string Slot { get; }
        public string Identity { get; }
        public long Tick { get; }
        public string Fingerprint { get; }
        public string Binding { get; }
        public LargeSaveVerificationWorker.Request? Request { get; set; }
    }

    public GameCallResult<PreparedFlightCheckpointReloadPlan> PrepareOnMainThread(
        PrepareFlightCheckpointReloadRequest request) => PrepareOnMainThread(request, null);

    private GameCallResult<PreparedFlightCheckpointReloadPlan> PrepareOnMainThread(
        PrepareFlightCheckpointReloadRequest request, CheckpointVerification? proof)
    {
        if (!_tickets.TryGetActiveTicket(request.ReloadToken, out var ticket, out var ticketRejection)
            || ticket is null)
        {
            return GameCallResult<PreparedFlightCheckpointReloadPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.SessionNotOwned,
                ticketRejection,
                false,
                "Use only the reusable reload token exposed for the exact pre-flight checkpoint."));
        }

        if (!TryValidateReloadContext(ticket, out var rejection, verifyFile: proof is null))
        {
            return GameCallResult<PreparedFlightCheckpointReloadPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.StaleState,
                rejection,
                true,
                "Wait for a clear flight failure or an idle main menu, then prepare the same exact checkpoint again."));
        }

        var returnOnlyFailure = ValidateReturnOnlyTask(ticket, request.ReturnOnlyTask, out var originalJourneyJson);
        if (returnOnlyFailure is not null)
            return GameCallResult<PreparedFlightCheckpointReloadPlan>.Failed(ReturnOnlyError(returnOnlyFailure));

        using var verified = proof is null ? null : TakeVerifiedLease(ticket, proof);
        if (proof is not null && verified is null)
            return GameCallResult<PreparedFlightCheckpointReloadPlan>.Failed(CheckpointEvidenceUnavailable());

        var payload = new ReloadPlanPayload(ticket, request.ReturnOnlyTask, originalJourneyJson, proof?.Binding);
        PreparedPlan<ReloadPlanPayload> plan;
        try
        {
            plan = _plans.Add(payload.Fingerprint, payload);
        }
        catch (InvalidOperationException)
        {
            return GameCallResult<PreparedFlightCheckpointReloadPlan>.Failed(BridgeError.Create(
                BridgeErrorCodes.ServerBusy,
                "Too many flight-checkpoint reload plans are active.",
                true,
                "Wait for old plans to expire, then prepare the same checkpoint again."));
        }

        var blockers = new List<WriteBlocker>();
        if (!_writesConfigured)
        {
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.WritesDisabled,
                Message = "Flight-checkpoint reload is blocked because Safety.AllowWrites is false.",
            });
        }

        return GameCallResult<PreparedFlightCheckpointReloadPlan>.Succeeded(new PreparedFlightCheckpointReloadPlan
        {
            Prepared = true,
            PlanToken = plan.Token,
            ExpiresAtUtc = plan.ExpiresAtUtc,
            CheckpointId = ticket.CheckpointId,
            OriginPlanetId = ticket.OriginPlanetId,
            DestinationPlanetId = ticket.DestinationPlanetId,
            SavedGameTick = ticket.SavedGameTick,
            CommitAllowedNow = blockers.Count == 0,
            CommitBlockers = blockers,
            CompletionCondition = "DSP loads only the internally generated pre-flight save whose exact name and game tick match the protected reusable ticket; the embedded primary owned-save identity, origin planet, and peaceful mode must match before adoption. Sandbox state and resource multiplier are preserved and reported but do not gate adoption.",
            ReturnOnlyTask = payload.ReturnOnlyTask is null ? null
                : PluginJson.Deserialize<VoyagerReturnOnlyRecoveryRequest>(PluginJson.Serialize(payload.ReturnOnlyTask)),
        });
    }

    public GameCallResult<FlightCheckpointReloadResult> CommitOnMainThread(
        CommitFlightCheckpointReloadRequest request) => CommitOnMainThread(request, null);

    private GameCallResult<FlightCheckpointReloadResult> CommitOnMainThread(
        CommitFlightCheckpointReloadRequest request, CheckpointVerification? proof)
    {
        if (!Guid.TryParse(request.IdempotencyKey, out _))
        {
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.InvalidRequest,
                "A UUID idempotency key is required.",
                false,
                "Generate one UUID and reuse it only for retries of this exact checkpoint reload commit."));
        }

        var fingerprint = CommitFingerprint(request);
        if (_idempotency.TryGet(
            IdempotencyScope,
            request.IdempotencyKey,
            fingerprint,
            out var replay,
            out var conflict))
        {
            return GameCallResult<FlightCheckpointReloadResult>.Succeeded(CloneAsReplay(replay!));
        }

        if (conflict)
        {
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyConflict,
                "The idempotency key is already bound to another checkpoint reload.",
                false,
                "Reuse it only for the original reload or generate a new UUID after preparing a new retry."));
        }

        if (!_writesConfigured)
        {
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.WritesDisabled,
                "Flight-checkpoint reload is blocked because Safety.AllowWrites is false.",
                false,
                "Enable writes and prepare the exact checkpoint again."));
        }

        if (!_idempotency.HasCapacity(IdempotencyScope))
        {
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyCapacityExceeded,
                "The idempotency cache has no capacity for another flight-checkpoint reload.",
                false,
                "Restart the Plugin without loading another save, then use the same protected checkpoint token."));
        }

        if (!_plans.TryTake(request.PlanToken, out var plan, out var expired) || plan is null)
        {
            return PlanUnavailable(expired);
        }

        var payload = plan.Payload;
        if (payload.VerificationBinding is not null && payload.VerificationBinding != proof?.Binding)
            return GameCallResult<FlightCheckpointReloadResult>.Failed(CheckpointEvidenceUnavailable());
        if (payload.ReturnOnlyTask is not null && !request.UserConfirmedInConversation)
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(BridgeErrorCodes.InvalidRequest,
                "The new finite return-only task and loss of all unsaved progress require explicit owner confirmation.",
                false, "Do not load or grant time without the owner's separate approval."));
        var rejection = "The reusable flight-checkpoint ticket changed after prepare.";
        if (!_tickets.TryGetActiveTicket(payload.Ticket.ReloadToken, out var current, out _)
            || current is null
            || !string.Equals(new ReloadPlanPayload(current, payload.ReturnOnlyTask,
                payload.ReturnOnlyTask is null ? "" : PluginJson.Serialize(_tickets.VoyagerJourney)).Fingerprint,
                payload.Fingerprint, StringComparison.Ordinal)
            || !TryValidateReloadContext(current, out rejection, verifyFile: proof is null))
        {
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.StaleState,
                rejection,
                true,
                "Do not load another save; inspect the exact checkpoint state and prepare it again."));
        }
        var returnOnlyFailure = ValidateReturnOnlyTask(current, payload.ReturnOnlyTask, out _);
        if (returnOnlyFailure is not null)
            return GameCallResult<FlightCheckpointReloadResult>.Failed(ReturnOnlyError(returnOnlyFailure));

        var action = new ReloadAction
        {
            ActionId = Guid.NewGuid().ToString("D"),
            Ticket = current,
            SourceSessionId = _sessions.CaptureOnMainThread().SessionId,
            SourceGameTick = _sessions.CaptureOnMainThread().GameTick,
            IdempotencyKey = request.IdempotencyKey,
            ReturnOnlyTask = payload.ReturnOnlyTask,
            OriginalJourneyJson = payload.OriginalJourneyJson,
        };
        OwnedSaveRecoveryLease? checkpointLease = null;
        try
        {
            checkpointLease = proof is null ? _tickets.OpenVerifiedCheckpointLease(current) : TakeVerifiedLease(current, proof);
            if (checkpointLease is null)
                return GameCallResult<FlightCheckpointReloadResult>.Failed(CheckpointEvidenceUnavailable());
            _normalActions.NotifyFlightCheckpointReloadStartingOnMainThread(current);
            _sessions.ExpectNextSessionToBeLoadedFromFlightCheckpoint(current, checkpointLease);
            checkpointLease = null; // The session owns the read-only lease through native adoption.
        }
        catch (Exception exception)
        {
            checkpointLease?.Dispose();
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.ActionFailed,
                $"The exact checkpoint could not be armed before native dispatch ({exception.GetType().Name}); no native load was called.",
                false,
                "Keep the same checkpoint token, inspect local logs, and do not load another save."));
        }

        var result = new FlightCheckpointReloadResult
        {
            ActionId = action.ActionId,
            CheckpointId = current.CheckpointId,
            Accepted = true,
            IdempotentReplay = false,
            State = NormalActionStates.WaitingForGame,
        };
        if (!_idempotency.TryAdd(IdempotencyScope, request.IdempotencyKey, fingerprint, result))
        {
            _sessions.CancelExpectedFlightCheckpointSession();
            return GameCallResult<FlightCheckpointReloadResult>.Failed(BridgeError.Create(
                BridgeErrorCodes.IdempotencyCapacityExceeded,
                "The original checkpoint reload could not be registered before native dispatch; no native load was called.",
                false,
                "Inspect the original request and preserve the checkpoint; no native load was started."));
        }

        _actions[action.ActionId] = action;
        if (!_tickets.TryMarkReloadStarted(current.CheckpointId, action.ActionId, out var pendingRejection))
        {
            action.PreDispatchFailure = pendingRejection;
            result.Accepted = false;
            result.State = NormalActionStates.ActionFailed;
            _sessions.CancelExpectedFlightCheckpointSession();
            return GameCallResult<FlightCheckpointReloadResult>.Succeeded(result);
        }
        action.DispatchEntered = true;
        try
        {
            DSPGame.StartGame(current.CheckpointSaveName);
        }
        catch (Exception exception)
        {
            action.DispatchOutcomeUnknown = true;
            action.UnknownReason = $"The original checkpoint load entered native dispatch and then threw ({exception.GetType().Name}); loading may have started. Reconcile only this action; never rekey or replay.";
            result.State = NormalActionStates.OutcomeUnknown;
            // Keep the exact source lease/expectation until native adoption, a
            // verified rejection, or the bounded wait. The durable pending marker
            // also fences fresh reloads after a process restart.
            _sessions.QuarantineWritesOnMainThread(action.ActionId, action.UnknownReason);
        }
        return GameCallResult<FlightCheckpointReloadResult>.Succeeded(result);
    }

    public bool TryGetActionResultOnMainThread(string actionId, out ActionResultSnapshot? result)
    {
        if (!_actions.TryGetValue(actionId, out var action))
        {
            result = null;
            return false;
        }

        if (action.CompletedSnapshot is not null)
        {
            result = action.ReturnOnlyTask is null ? action.CompletedSnapshot : CopyResult(action.CompletedSnapshot);
            return true;
        }

        var session = _sessions.CaptureOnMainThread();
        result = new ActionResultSnapshot
        {
            ActionId = action.ActionId,
            ActionKind = "reload-flight-checkpoint",
            State = action.DispatchOutcomeUnknown ? NormalActionStates.OutcomeUnknown : NormalActionStates.WaitingForGame,
            Terminal = false,
            Succeeded = false,
            FlightCheckpointId = action.Ticket.CheckpointId,
            FlightCheckpointReloadToken = action.Ticket.ReloadToken,
            FlightCheckpointGameTick = action.Ticket.SavedGameTick,
            IdempotencyKey = action.IdempotencyKey,
            Message = action.DispatchOutcomeUnknown ? action.UnknownReason
                : "DSP accepted the exact internally named pre-flight checkpoint; Spherewright is validating its reusable provenance proof.",
        };
        result.NativeFirstFailure = action.FirstFailure?.Copy();
        if (!action.DispatchEntered)
        {
            result.State = NormalActionStates.ActionFailed;
            result.Terminal = true;
            result.Message = action.PreDispatchFailure ?? "No native checkpoint load was dispatched.";
            return true;
        }
        if (session.GameLoaded
            && session.OwnedBySpherewright
            && string.Equals(session.SaveName, action.Ticket.OwnedSaveName, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(session.SessionId)
            && !string.Equals(session.SessionId, action.SourceSessionId, StringComparison.Ordinal)
            && session.CurrentSessionLoadedFromFlightCheckpoint
            && string.Equals(session.FlightCheckpointId, action.Ticket.CheckpointId, StringComparison.Ordinal)
            && session.LocalPlanetId == action.Ticket.OriginPlanetId
            && session.GameTick >= action.Ticket.SavedGameTick)
        {
            if (action.Ticket.ReloadPending
                && !_tickets.TryMarkReloadReconciled(action.Ticket.CheckpointId, action.ActionId, out var reconciliationRejection))
            {
                action.DispatchOutcomeUnknown = true;
                action.UnknownReason ??= reconciliationRejection
                    + " Preserve the original action; do not replay the native load.";
                result.State = NormalActionStates.OutcomeUnknown;
                result.Message = action.UnknownReason;
                _sessions.QuarantineWritesOnMainThread(action.ActionId, action.UnknownReason);
                if (action.ReturnOnlyTask is not null)
                {
                    RetainReturnOnlyMetadataFailure(action, result, session, "checkpoint_reload_reconciled", reconciliationRejection);
                    result.Message += " " + _sessions.PauseFailedReturnOnlyRecoveryOnMainThread(session.SessionId!,
                        action.Ticket.OwnedSaveName, action.Ticket.CheckpointId);
                }
                return true;
            }
            if (!action.ReturnOnlyAccountingReconciled
                && !_tickets.TryReconcileVoyagerRecovery(action.Ticket, out var journeyRejection, action.SourceGameTick))
            {
                action.DispatchOutcomeUnknown = true;
                action.UnknownReason ??= journeyRejection;
                result.State = NormalActionStates.OutcomeUnknown;
                result.Message = action.UnknownReason;
                _sessions.QuarantineWritesOnMainThread(action.ActionId, action.UnknownReason);
                if (action.ReturnOnlyTask is not null)
                {
                    RetainReturnOnlyMetadataFailure(action, result, session, "original_journey_reconciled", journeyRejection);
                    result.Message += " " + _sessions.PauseFailedReturnOnlyRecoveryOnMainThread(session.SessionId!,
                        action.Ticket.OwnedSaveName, action.Ticket.CheckpointId);
                }
                return true;
            }
            if (action.ReturnOnlyTask is not null && !action.ReturnOnlyAccountingReconciled && !_tickets.TryGrantRecoveredReturnOnlyTask(action.Ticket,
                action.ReturnOnlyTask, action.OriginalJourneyJson, action.ActionId, session.SessionId!, session.GameTick,
                DateTimeOffset.UtcNow, out var taskRejection, out var taskFailure))
            {
                action.DispatchOutcomeUnknown = true;
                action.UnknownReason ??= taskRejection;
                action.FirstFailure ??= taskFailure;
                result.NativeFirstFailure = action.FirstFailure?.Copy();
                result.State = NormalActionStates.OutcomeUnknown;
                result.Message = action.UnknownReason;
                _sessions.QuarantineWritesOnMainThread(action.ActionId, action.UnknownReason);
                result.Message += " " + _sessions.PauseFailedReturnOnlyRecoveryOnMainThread(session.SessionId!,
                    action.Ticket.OwnedSaveName, action.Ticket.CheckpointId);
                return true;
            }
            if (action.ReturnOnlyTask is not null)
            {
                action.ReturnOnlyAccountingReconciled = true;
                action.ReturnOnlyHealthStartedUtc ??= DateTimeOffset.UtcNow;
                if (!_sessions.RegisterCheckpointReturnAdoption(action.Ticket, action.ActionId, out var witnessRejection))
                {
                    action.FirstFailure ??= NativeResumeDecisionEvidence.UnobservedFailure("return_only_checkpoint_witness_unproved",
                        "checkpoint_idle_witness", session.GameTick, DateTimeOffset.UtcNow, witnessRejection);
                }
                if (action.FirstFailure is null
                    && !_normalActions.ObserveRecoveredReturnOnlyHealthOnMainThread(action.Ticket, action.ActionId, out var healthFailure))
                {
                    if (healthFailure is null)
                    {
                        if (DateTimeOffset.UtcNow - action.ReturnOnlyHealthStartedUtc.Value
                            <= TimeSpan.FromSeconds(NativeResumeContactPolicy.MaximumWallSeconds))
                        {
                            result.State = NormalActionStates.WaitingForGame;
                            result.Message = "Exact checkpoint identity and accounting are adopted; waiting for the original Native501 idle/energy handoff. Health is not proved yet.";
                            return true;
                        }
                        healthFailure = NativeResumeDecisionEvidence.UnobservedFailure("return_only_checkpoint_native501_not_observed",
                            "checkpoint_idle_observer_wait", session.GameTick, DateTimeOffset.UtcNow, "native501_observed");
                    }
                    action.FirstFailure = healthFailure.Copy();
                }
                if (action.FirstFailure is not null)
                {
                    result.NativeFirstFailure = action.FirstFailure.Copy();
                    result.State = NormalActionStates.ActionFailed; result.Terminal = true; result.Succeeded = false;
                    result.Message = "The exact checkpoint was loaded, but its Native health handoff failed: " + action.FirstFailure.Code;
                    _sessions.FinishCheckpointReturnHandoff(action.ActionId, action.FirstFailure);
                    _sessions.QuarantineWritesOnMainThread(action.ActionId, result.Message);
                    result.Message += " " + _sessions.PauseFailedReturnOnlyRecoveryOnMainThread(session.SessionId!,
                        action.Ticket.OwnedSaveName, action.Ticket.CheckpointId);
                    action.CompletedSnapshot = CopyResult(result);
                    return true;
                }
            }
            if (action.DispatchOutcomeUnknown && session.WriteQuarantineActionId == action.ActionId)
                _sessions.TryClearQuarantineOnMainThread(action.ActionId, action.UnknownReason!, out _);
            result.State = NormalActionStates.Completed;
            result.Terminal = true;
            result.Succeeded = true;
            result.SessionId = session.SessionId;
            result.PlanetId = session.LocalPlanetId;
            result.ReconciledFromOutcomeUnknown = action.DispatchOutcomeUnknown;
            result.ReconciledAtGameTick = action.DispatchOutcomeUnknown ? session.GameTick : null;
            result.Message = "The exact pre-flight checkpoint passed provenance checks and is ready to retry the same flight; the primary owned save was not replaced.";
            if (action.ReturnOnlyTask is not null)
                result.Message = "The exact interrupted return checkpoint passed identity, conserved accounting and its Native501 idle/energy handoff. A separately confirmed finite task permits only the original-home return and normal Save.";
            action.CompletedSnapshot = action.ReturnOnlyTask is null ? result : CopyResult(result);
        }
        else if (!string.IsNullOrWhiteSpace(_sessions.FlightCheckpointAdoptionError))
        {
            // A failed adoption check or bounded wait does not prove that the
            // original native dispatch never loaded. Keep the original action
            // pending rather than turn uncertainty into permission to retry.
            action.DispatchOutcomeUnknown = true;
            action.UnknownReason ??= _sessions.FlightCheckpointAdoptionError
                + " Reconcile only the original checkpoint action; do not rekey or replay.";
            result.State = NormalActionStates.OutcomeUnknown;
            result.Message = action.UnknownReason;
            _sessions.QuarantineWritesOnMainThread(action.ActionId, action.UnknownReason);
        }

        return true;
    }

    private static void RetainReturnOnlyMetadataFailure(ReloadAction action, ActionResultSnapshot result,
        SessionState session, string predicate, string detail)
    {
        var e = new NativeResumeDecisionEvidence("return_only_recovery_persistence", session.GameTick, DateTimeOffset.UtcNow, true);
        e.Number("new_tick_cap", action.ReturnOnlyTask!.MaximumGameTicks);
        e.Number("source_checkpoint_tick", action.Ticket.SavedGameTick);
        e.Require(predicate, null); // A persistence failure does not prove its final disk state.
        e.NotReached("new_task_granted", "native_return", "home_save");
        var cut = e.Failure(BridgeErrorCodes.ActionOutcomeUnknown);
        cut.Observations["persistence_result"] = detail;
        action.FirstFailure ??= cut;
        result.NativeFirstFailure = action.FirstFailure.Copy();
    }

    private Spherewright.Contracts.Players.NativeResumeFailureSnapshot? ValidateReturnOnlyTask(
        FlightCheckpointTicket ticket, VoyagerReturnOnlyRecoveryRequest? request, out string originalJourneyJson)
    {
        originalJourneyJson = "";
        if (request is null) return null;
        var now = DateTimeOffset.UtcNow;
        var invalid = VoyagerReturnOnlyRecoveryPolicy.RequestFailure(request, now);
        if (invalid is not null) return invalid;
        var session = _sessions.CaptureOnMainThread();
        var j = _tickets.VoyagerJourney;
        var e = new NativeResumeDecisionEvidence("return_only_checkpoint_binding", session.GameTick, now, true);
        e.Number("checkpoint_tick", ticket.SavedGameTick);
        e.Number("original_spent_ticks", j?.SpentGameTicks);
        e.Number("original_maximum_ticks", j?.MaximumGameTicks);
        e.Number("new_tick_cap", request.MaximumGameTicks);
        e.Number("new_wall_seconds_remaining", (request.DeadlineUtc - now).TotalSeconds);
        var checks = new (string Name, bool? Value)[] {
            ("idle_main_menu", !session.GameLoaded),
            ("exact_approved_checkpoint", FlightCheckpointStore.CheckpointMatchesReturnTask(ticket, request)),
            ("original_journey_observed", j is not null),
            ("original_return_leg", j?.ReturnLeg),
            ("original_interrupted_phase", j is null ? null : j.Phase == "return" || j.Phase == "recovery_required" || j.Phase == "outcome_unknown"),
            ("no_previous_return_only_grant", j is null ? null : j.ReturnOnlyTask is null),
            ("original_journey_checkpoint", j is null ? null : j.JourneyId == ticket.VoyagerJourneyId && j.ActiveCheckpointId == ticket.CheckpointId && j.ActiveActionId == ticket.LastAttemptActionId),
            ("original_home_direction", j is null ? null : j.HomePlanetId == ticket.DestinationPlanetId && j.HomeStarId == ticket.DestinationStarId && j.RemotePlanetId == ticket.OriginPlanetId && j.DestinationStarId == ticket.OriginStarId),
            ("original_owned_native", j is null ? null : j.OwnedSaveName == ticket.OwnedSaveName && j.GameVersion == ticket.GameVersion),
            ("native_launch_was_armed", ticket.NativeLaunchArmed),
        };
        e.NotReached(checks.Select(c => c.Name).ToArray());
        e.NotReached("native_load", "healthy_takeover", "native_return", "home_save");
        foreach (var check in checks)
            if (!e.Require(check.Name, check.Value)) return e.Failure(BridgeErrorCodes.StaleState);
        originalJourneyJson = PluginJson.Serialize(j);
        return null;
    }

    private static BridgeError ReturnOnlyError(Spherewright.Contracts.Players.NativeResumeFailureSnapshot failure)
    {
        var error = BridgeError.Create(failure.Code, "The fresh return-only recovery premise failed: " + failure.FirstFailedPredicate,
            false, "Preserve the original checkpoint, action and ledger. Do not load or renew the old task.");
        error.NativeFirstFailure = failure;
        return error;
    }

    private bool TryValidateReloadContext(FlightCheckpointTicket ticket, out string rejection, bool verifyFile)
    {
        if (verifyFile && !_tickets.TryValidateCheckpointFile(ticket, out rejection))
        {
            return false;
        }

        var session = _sessions.CaptureOnMainThread();
        if (session.GameLoaded)
        {
            if (!session.OwnedBySpherewright
                || !string.Equals(session.SaveName, ticket.OwnedSaveName, StringComparison.Ordinal))
            {
                rejection = "An active game may be replaced only by a checkpoint bound to that exact owned save.";
                return false;
            }

            if (!FlightCheckpointStore.IsRecoveryRequired(ticket))
            {
                rejection = "The bound flight has not reached a persisted recovery-required state.";
                return false;
            }

            if (!session.CurrentSessionLoadedFromFlightCheckpoint
                && !_normalActions.HasRecoveryRequiredFlightOnMainThread(ticket.CheckpointId))
            {
                rejection = "The current process has no terminal failed-flight evidence for this checkpoint.";
                return false;
            }
        }
        else
        {
            var readiness = TestWorldCoordinator.ValidateMainMenuReady();
            if (readiness is not null)
            {
                rejection = readiness.Message;
                return false;
            }

            if (!FlightCheckpointStore.IsRecoveryRequired(ticket)
                && !(FlightCheckpointStore.IsAttemptInFlight(ticket)
                     && !IsLiveDspProcess(ticket.SourceProcessId)))
            {
                rejection = "The checkpoint is neither recovery-required nor an interrupted in-flight attempt from a terminated DSP process.";
                return false;
            }
        }

        return _normalActions.CanReloadFlightCheckpointOnMainThread(ticket, out rejection);
    }

    private static bool IsLiveDspProcess(int processId)
    {
        try
        {
            using (var process = Process.GetProcessById(processId))
            {
                return !process.HasExited
                    && string.Equals(process.ProcessName, "DSPGAME", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception exception) when (
            exception is ArgumentException
            || exception is InvalidOperationException
            || exception is Win32Exception)
        {
            return false;
        }
    }

    private static ActionResultSnapshot CopyResult(ActionResultSnapshot result) =>
        PluginJson.Deserialize<ActionResultSnapshot>(PluginJson.Serialize(result))
            ?? throw new InvalidOperationException("A completed return recovery snapshot could not be copied.");

    private static FlightCheckpointReloadResult CloneAsReplay(FlightCheckpointReloadResult result) =>
        new FlightCheckpointReloadResult
        {
            ActionId = result.ActionId,
            CheckpointId = result.CheckpointId,
            Accepted = result.Accepted,
            IdempotentReplay = true,
            State = result.State,
        };

    private sealed class ReloadPlanPayload
    {
        public ReloadPlanPayload(FlightCheckpointTicket ticket, VoyagerReturnOnlyRecoveryRequest? returnOnlyTask = null,
            string originalJourneyJson = "", string? verificationBinding = null)
        {
            Ticket = ticket;
            ReturnOnlyTask = returnOnlyTask is null ? null
                : PluginJson.Deserialize<VoyagerReturnOnlyRecoveryRequest>(PluginJson.Serialize(returnOnlyTask));
            OriginalJourneyJson = originalJourneyJson;
            VerificationBinding = verificationBinding;
            Fingerprint = CanonicalStateHash.Combine(
                "reload-flight-checkpoint",
                ticket.CheckpointId,
                ticket.ReloadToken,
                ticket.CheckpointSaveName,
                ticket.OwnedSaveName,
                ticket.SourceSessionId,
                ticket.SourceRevision,
                ticket.GameVersion,
                ticket.OriginPlanetId,
                ticket.DestinationPlanetId,
                ticket.OriginStarId,
                ticket.DestinationStarId,
                ticket.VoyagerJourneyId,
                ticket.NativeLaunchArmed,
                ticket.SavedGameTick,
                ticket.CheckpointFileFingerprint,
                ticket.LifecycleState,
                ticket.LastAttemptActionId,
                ticket.RecoveryRequiredAtGameTick,
                ticket.ReloadActionId,
                ticket.PlayerStateHash,
                ticket.StarSystemStateHash,
                ticket.IssuedAtUtc, PluginJson.Serialize(ReturnOnlyTask), OriginalJourneyJson);
        }

        public FlightCheckpointTicket Ticket { get; }

        public string Fingerprint { get; }
        public VoyagerReturnOnlyRecoveryRequest? ReturnOnlyTask { get; }
        public string OriginalJourneyJson { get; }
        public string? VerificationBinding { get; }
    }

    private sealed class ReloadAction
    {
        public string ActionId { get; set; } = string.Empty;

        public FlightCheckpointTicket Ticket { get; set; } = null!;

        public string? SourceSessionId { get; set; }
        public long? SourceGameTick { get; set; }
        public string IdempotencyKey { get; set; } = string.Empty;
        public bool DispatchEntered { get; set; }
        public bool DispatchOutcomeUnknown { get; set; }
        public string? UnknownReason { get; set; }
        public string? PreDispatchFailure { get; set; }
        public ActionResultSnapshot? CompletedSnapshot { get; set; }
        public VoyagerReturnOnlyRecoveryRequest? ReturnOnlyTask { get; set; }
        public string OriginalJourneyJson { get; set; } = "";
        public Spherewright.Contracts.Players.NativeResumeFailureSnapshot? FirstFailure { get; set; }
        public bool ReturnOnlyAccountingReconciled { get; set; }
        public DateTimeOffset? ReturnOnlyHealthStartedUtc { get; set; }
    }
}
