using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

internal sealed partial class NormalGameActionCoordinator
{
    // True means this path owns startup, including a refusal. Only the pre-existing
    // unsupported version/platform/root cases may select the synchronous reader.
    private bool TryStartFreshFlightCheckpointOnMainThread(ActionRecord action)
    {
        var session = _sessions.CaptureOnMainThread();
        if (!OwnedWorldVersionCompatibilityPolicy.IsResearchedTarget(session.GameVersion)) return false;
        action.FreshCheckpointGeneration = _sessions.CheckpointVerificationGeneration;
        if (!session.GameLoaded || !session.OwnedBySpherewright || session.SessionId != action.SessionId
            || string.IsNullOrWhiteSpace(session.SaveName) || session.LocalPlanetId != action.PlanetId
            || session.PeacefulMode != PeacefulModeStates.ConfirmedPeaceful || !session.WritesAllowed)
        {
            FinishFreshFlightCheckpoint(action, "The exact writable Peaceful origin is unavailable.");
            return true;
        }

        FlightCheckpointTicket ticket;
        string destination;
        LargeSaveVerificationWorker.SaveCreationAdmission? reserved;
        try
        {
            ticket = _flightCheckpoints.CreateDraft(session.SaveName!, action.SessionId, session.Revision,
                action.PlanetId, action.Plan.DestinationPlanetId, action.Plan.PlayerStateHash, action.Plan.StarSystemStateHash);
            destination = Path.GetFullPath(GameSave.SavePath(ticket.CheckpointSaveName));
            var worker = _flightCheckpoints.GetCheckpointVerifier(Path.GetDirectoryName(destination)!, out var rootChanged);
            if (rootChanged)
            {
                FinishFreshFlightCheckpoint(action, "The checkpoint save root changed. " + FlightCheckpointStore.VerificationRootChangedRecovery);
                return true;
            }
            if (worker is null) return false;
            if (Path.GetFileName(destination) != ticket.CheckpointSaveName + ".dsv"
                || ticket.GameVersion != session.GameVersion || DateTimeOffset.UtcNow >= action.PreparedExpiresAtUtc)
            {
                FinishFreshFlightCheckpoint(action, "The exact checkpoint destination, version or plan lifetime changed.");
                return true;
            }

            ticket.SavedGameTick = GameMain.gameTick;
            reserved = worker.TryReserveCheckpoint(destination, ticket.OwnedSaveName, ticket.SavedGameTick);
        }
        catch (Exception exception)
        {
            FinishFreshFlightCheckpoint(action, $"The original checkpoint could not be admitted before save ({exception.GetType().Name}).");
            return true;
        }

        using var admission = reserved;
        if (admission is null)
        {
            FinishFreshFlightCheckpoint(action, "The shared checkpoint verifier is busy. No save was attempted.");
            return true;
        }

        var creation = new FlightCheckpointCreation(ticket, destination, action.ActionId, action.IdempotencyKey,
            _sessions.CheckpointVerificationGeneration);
        var nativeEntered = false;
        var intentRecorded = false;
        var saveConfirmed = false;
        try
        {
            if (DateTimeOffset.UtcNow >= action.PreparedExpiresAtUtc)
            {
                FinishFreshFlightCheckpoint(action, "The original checkpoint admission expired before recording intent.");
                return true;
            }
            _flightCheckpoints.BeginCreation(creation);
            intentRecorded = true;
            using var completed = CompletedCheckpointSave.Run(destination, ticket.OwnedSaveName, ticket.GameVersion,
                ticket.SavedGameTick, name =>
                {
                    RequireCreationDestination(creation, name);
                    if (DateTimeOffset.UtcNow >= action.PreparedExpiresAtUtc)
                        throw new OperationCanceledException("The original checkpoint admission expired before native save.");
                    GameMain.gameName = ticket.OwnedSaveName;
                    nativeEntered = true;
                    return GameSave.SaveCurrentGame(name);
                }, () =>
                {
                    RequireCreationDestination(creation, ticket.CheckpointSaveName);
                    return GameMain.gameTick;
                });
            if (completed is null)
            {
                FinishFreshFlightCheckpoint(action, "DSP did not confirm the original native save.", uncertain: true);
                return true;
            }
            saveConfirmed = true;

            var now = DateTimeOffset.UtcNow;
            var remaining = action.PreparedExpiresAtUtc - now;
            var age = remaining < LargeSaveVerificationWorker.MaximumAge ? remaining : LargeSaveVerificationWorker.MaximumAge;
            if (age < TimeSpan.FromMilliseconds(1))
            {
                FinishFreshFlightCheckpoint(action, "The confirmed save could not be verified within the original admission lifetime.");
                return true;
            }
            var request = admission.Start(completed, CancellationToken.None, age);
            action.PendingCheckpoint = new PendingFlightCheckpoint(creation, request, now + age);
            action.State = NormalActionStates.WaitingForGame;
            action.Message = "The original native save completed. The protected pre-flight file is being verified before departure.";
        }
        catch (Exception exception)
        {
            if (intentRecorded && !nativeEntered)
            {
                try { _flightCheckpoints.ClearUnusedCreation(creation); }
                catch (Exception cleanupException)
                {
                    FinishFreshFlightCheckpoint(action,
                        $"The unused creation marker could not be cleared ({cleanupException.GetType().Name}).", uncertain: true);
                    return true;
                }
            }

            var uncertain = (!intentRecorded && _flightCheckpoints.OwnsPendingCreation(creation))
                || (nativeEntered && !saveConfirmed);
            FinishFreshFlightCheckpoint(action,
                $"The original checkpoint could not be established ({exception.GetType().Name}).", uncertain);
        }
        return true;
    }

    private static void RequireCreationDestination(FlightCheckpointCreation creation, string name)
    {
        if (name != creation.Ticket.CheckpointSaveName
            || !string.Equals(creation.Destination, Path.GetFullPath(GameSave.SavePath(name)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The generated checkpoint destination changed at the native save boundary.");
    }

    private void CompleteFreshFlightCheckpointOnMainThread(ActionRecord action, PendingFlightCheckpoint pending)
    {
        var request = pending.Request;
        if (DateTimeOffset.UtcNow >= pending.ExpiresAtUtc)
        {
            CancelFreshFlightCheckpoint(action, pending, "The original checkpoint admission expired.");
            return;
        }
        if (!request.Completion.IsCompleted) return;

        action.PendingCheckpoint = null;
        using (request)
        {
            if (request.Completion.Status != TaskStatus.RanToCompletion)
            {
                _ = request.Completion.Exception;
                FinishFreshFlightCheckpoint(action, "The original save did not yield admissible first evidence.");
                return;
            }

            var creation = pending.Creation;
            var ticket = creation.Ticket;
            using var lease = request.Take(_ => true);
            if (lease is null)
            {
                FinishFreshFlightCheckpoint(action, "No live verification lease remained to reconcile the original save.");
                return;
            }

            string? rejection;
            try { rejection = ValidateFreshDepartureOnMainThread(action, pending); }
            catch (Exception exception)
            {
                rejection = $"Final departure checks could not complete ({exception.GetType().Name}).";
            }
            if (rejection is not null)
            {
                FinishRejectedVerifiedCreation(action, creation, lease, rejection);
                return;
            }

            try
            {
                if (!_flightCheckpoints.TryPublishFreshCheckpoint(creation, lease, pending.ExpiresAtUtc, out var persistenceRejection))
                {
                    FinishRejectedVerifiedCreation(action, creation, lease, persistenceRejection);
                    return;
                }
            }
            catch (Exception exception)
            {
                FinishFreshFlightCheckpoint(action,
                    $"The fingerprint-bearing checkpoint ticket could not be confirmed durable ({exception.GetType().Name}).",
                    uncertain: true);
                return;
            }

            BindFlightCheckpoint(action, ticket);
            try
            {
                _sessions.MarkCurrentSessionFlightCheckpoint(ticket, afterActionStart: true);
                if (DateTimeOffset.UtcNow >= pending.ExpiresAtUtc)
                {
                    FinishFreshFlightCheckpoint(action, "The original departure admission expired after checkpoint persistence.");
                    return;
                }
                EnterAdmittedInterplanetaryFlightOnMainThread(action, pending.ExpiresAtUtc);
            }
            catch (Exception exception)
            {
                var possibleDeparture = action.FlightControlStartedAtGameTick.HasValue;
                FinishFreshFlightCheckpoint(action, $"The published checkpoint remains bound after {exception.GetType().Name}.",
                    uncertain: possibleDeparture, possibleDeparture: possibleDeparture);
                if (possibleDeparture) QuarantineOriginalFreshFlight(action);
            }
        }
    }

    private string? ValidateFreshDepartureOnMainThread(ActionRecord action, PendingFlightCheckpoint pending)
    {
        var creation = pending.Creation;
        var ticket = creation.Ticket;
        var session = _sessions.CaptureOnMainThread();
        if (ticket.SourceSessionId != action.SessionId || creation.ActionId != action.ActionId
            || creation.IdempotencyKey != action.IdempotencyKey || ticket.OriginPlanetId != action.PlanetId
            || ticket.DestinationPlanetId != action.Plan.DestinationPlanetId
            || action.Terminal || !session.GameLoaded || !session.OwnedBySpherewright
            || session.SessionId != ticket.SourceSessionId || session.SaveName != ticket.OwnedSaveName
            || _sessions.CheckpointVerificationGeneration != creation.SessionGeneration
            // StartActionOnMainThread has advanced revision once since the exact save boundary.
            || session.Revision != ticket.SourceRevision + 1 || session.LocalPlanetId != ticket.OriginPlanetId
            || session.GameVersion != ticket.GameVersion || session.PeacefulMode != PeacefulModeStates.ConfirmedPeaceful
            || session.WriteHealth != WriteHealthStates.Healthy || GameMain.gameTick < ticket.SavedGameTick
            || session.WriteBlockers.Any(blocker => blocker.Code != BridgeErrorCodes.ServerBusy
                || blocker.Message != FlightCheckpointStore.PendingCreationBlockerMessage))
            return "The original action, owned session, revision or write admission changed during verification.";
        RequireCreationDestination(creation, ticket.CheckpointSaveName);
        var error = RevalidateInterplanetaryFlightPlanOnMainThread(action.Plan);
        if (error is not null) return error.Message;
        return DateTimeOffset.UtcNow >= pending.ExpiresAtUtc ? "The original departure admission expired." : null;
    }

    private void FinishRejectedVerifiedCreation(ActionRecord action, FlightCheckpointCreation creation,
        OwnedSaveRecoveryLease lease, string rejection)
    {
        // Never retire a different action's marker. All other refusal reasons
        // are compatible with retirement if the exact unpublished file is still held.
        try
        {
            if (action.ActionId != creation.ActionId || action.IdempotencyKey != creation.IdempotencyKey
                || !_flightCheckpoints.TryRetireUnpublishedCreation(creation, lease))
                rejection += " The exact unpublished save and creation marker still require reconciliation.";
        }
        catch (Exception exception)
        {
            FinishFreshFlightCheckpoint(action,
                $"{rejection} The creation marker could not be retired ({exception.GetType().Name}).", uncertain: true);
            return;
        }
        FinishFreshFlightCheckpoint(action, rejection);
    }

    private bool TryArmFreshDepartureOnMainThread(ActionRecord action, DateTimeOffset deadline)
    {
        if (DateTimeOffset.UtcNow >= deadline)
        {
            FinishFreshFlightCheckpoint(action, "The original departure admission expired before arming.");
            return false;
        }

        string rejection;
        try
        {
            if (!_flightCheckpoints.TryArmPublishedFreshDeparture(action.FlightCheckpointId!, action.ActionId, GameMain.gameTick, out rejection))
                return FinishUncertainDepartureArm(action, rejection);
            if (DateTimeOffset.UtcNow < deadline) return true;
            if (!_flightCheckpoints.TryDisarmUnenteredFreshDeparture(action.FlightCheckpointId!, action.ActionId, out rejection))
                return FinishUncertainDepartureArm(action, rejection);
        }
        catch (Exception exception)
        {
            return FinishUncertainDepartureArm(action, exception.GetType().Name);
        }

        FinishFreshFlightCheckpoint(action, "The original departure admission expired after arming. Its unentered arm was cleared.");
        return false;
    }

    private bool FinishUncertainDepartureArm(ActionRecord action, string reason)
    {
        FinishFreshFlightCheckpoint(action, "The durable departure arm could not be reconciled. " + reason, uncertain: true);
        QuarantineOriginalFreshFlight(action);
        return false;
    }

    private void QuarantineOriginalFreshFlight(ActionRecord action)
    {
        if (_sessions.MatchesFreshFlightEvidenceSession(action.SessionId, action.FreshCheckpointGeneration))
            _sessions.QuarantineWritesOnMainThread(action.ActionId, action.Message!);
    }

    private void CancelFreshFlightCheckpoint(ActionRecord action, PendingFlightCheckpoint pending, string reason)
    {
        action.PendingCheckpoint = null;
        using var request = pending.Request;
        using var lease = request.Take(_ => true);
        if (lease is not null)
        {
            FinishRejectedVerifiedCreation(action, pending.Creation, lease, reason);
            return;
        }

        _ = request.Completion.ContinueWith(faulted => { _ = faulted.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        FinishFreshFlightCheckpoint(action, reason + " No live proof remained to retire the unpublished save.");
    }

    private void FinishFreshFlightCheckpoint(ActionRecord action, string reason, bool uncertain = false, bool possibleDeparture = false)
    {
        action.State = uncertain ? NormalActionStates.OutcomeUnknown : NormalActionStates.ActionFailed;
        action.Terminal = true;
        action.RecoveryRequired = false;
        action.FreshFlightTerminalEvidence = true;
        if (_sessions.MatchesFreshFlightEvidenceSession(action.SessionId, action.FreshCheckpointGeneration))
        {
            action.CompletedAtGameTick = GameMain.gameTick;
            if (GameMain.mainPlayer?.package?.grids is not null)
                action.AfterInventory = CaptureInventory(GameMain.mainPlayer);
        }

        var departure = possibleDeparture ? "Native departure may have started. " : "Native departure was not started. ";
        action.Message = departure + reason;
        if (action.AfterInventory is null)
            action.Message += " Terminal inventory was unavailable for the original session.";
        if (uncertain) action.OriginalOutcomeMessage = action.Message;
    }

    private Dictionary<int, int>? ReadActionSnapshotInventory(ActionRecord action) =>
        action.AfterInventory ?? (action.FreshFlightTerminalEvidence ? null : CaptureInventory(GameMain.mainPlayer));

    internal sealed class PendingFlightCheckpoint
    {
        internal PendingFlightCheckpoint(FlightCheckpointCreation creation, LargeSaveVerificationWorker.Request request,
            DateTimeOffset expiresAtUtc)
        {
            Creation = creation;
            Request = request;
            ExpiresAtUtc = expiresAtUtc;
        }

        internal FlightCheckpointCreation Creation { get; }
        internal LargeSaveVerificationWorker.Request Request { get; }
        internal DateTimeOffset ExpiresAtUtc { get; }
    }
}
