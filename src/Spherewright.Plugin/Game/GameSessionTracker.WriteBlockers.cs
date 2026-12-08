using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

internal sealed partial class GameSessionTracker
{
    internal BridgeError? GetCheckpointCreationBlocker(CheckpointCreationOperation operation, string? resumeIdentity = null)
    {
        if (_flightCheckpoints?.HasPendingCreation != true
            || (operation == CheckpointCreationOperation.ProtectedPrimaryResume && resumeIdentity is not null
                && _flightCheckpoints.AllowsPendingCreationPrimaryResume(resumeIdentity)))
            return null;

        return BridgeError.Create(BridgeErrorCodes.ServerBusy, FlightCheckpointStore.PendingCreationBlockerMessage,
            false, "Preserve the exact checkpoint creation marker and original action for reconciliation.");
    }

    private SessionState DiscloseCheckpointCreationFence(SessionState state)
    {
        if (GetCheckpointCreationBlocker(CheckpointCreationOperation.OwnedWrite) is { } blocker)
            state.WriteBlockers.Add(new WriteBlocker { Code = blocker.Code, Message = blocker.Message });
        return state;
    }

    private List<string> CreateIdleCapabilities()
    {
        var capabilities = new List<string> { "bridge.status", "action.read" };
        if (ManagedCopyImports.Blocker is null || _resumeTickets?.HasCurrentTicket == true)
            capabilities.Insert(1, "owned-game.resume");
        if (ManagedCopyImports.Blocker is null && GetCheckpointCreationBlocker(CheckpointCreationOperation.NewWorld) is null)
            capabilities.Insert(1, "new-game.create");
        if (ManagedCopyImports.Blocker is null && _flightCheckpoints.HasCurrentTicket)
            capabilities.Add("flight-checkpoint.reload");
        return capabilities;
    }

    private List<string> CreateUnownedCapabilities()
    {
        var capabilities = new List<string> { "bridge.status", "session.safe-status" };
        if (ManagedCopyImports.Blocker is not null) capabilities.Add("action.read");
        if (_userSaveImportConfigured && ManagedCopyWriterAvailable && WriteHealth == WriteHealthStates.Healthy
            && GetCheckpointCreationBlocker(CheckpointCreationOperation.ManagedCopyImport) is null)
            capabilities.Add("user-save.import.prepare");
        return capabilities;
    }

    private List<WriteBlocker> CreateRestrictedWriteBlockers()
    {
        var blockers = new List<WriteBlocker>();
        if (CreateManagedCopyImportBlocker() is { } blocker) blockers.Add(blocker);
        else if (_userSaveImportConfigured && !ManagedCopyWriterAvailable)
            blockers.Add(new WriteBlocker { Code = BridgeErrorCodes.ActionRejected, Message = ManagedCopyWriterUnavailable });
        return blockers;
    }

    private List<WriteBlocker> CreateWriteBlockers(string peacefulState)
    {
        var blockers = new List<WriteBlocker>();
        if (CreateManagedCopyImportBlocker() is { } importBlocker) blockers.Add(importBlocker);
        if (_flightCheckpoints.VoyagerJourney?.ReturnOnlyScopeActive == true)
            blockers.Add(new WriteBlocker { Code = VoyagerReturnOnlyRecoveryPolicy.ScopeBlocker,
                Message = VoyagerReturnOnlyRecoveryPolicy.ScopeMessage });
        if (!string.IsNullOrEmpty(_flightCheckpoints.VoyagerJourneyLoadError))
            blockers.Add(new WriteBlocker { Code = BridgeErrorCodes.WriteSubsystemQuarantined,
                Message = _flightCheckpoints.VoyagerJourneyLoadError! });
        if (_flightCheckpoints.HasUnreconciledReload)
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.ServerBusy,
                Message = "The original checkpoint reload is unresolved; poll its exact action before any new write."
            });
        if (GetCheckpointCreationBlocker(CheckpointCreationOperation.OwnedWrite) is { } creationBlocker)
            blockers.Add(new WriteBlocker { Code = creationBlocker.Code, Message = creationBlocker.Message });
        if (CheckpointReturnHandoffPending)
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.BridgeNotReady,
                Message = CheckpointReturnPendingMessage
            });
        if (string.Equals(_writeHealth, WriteHealthStates.Quarantined, StringComparison.Ordinal))
        {
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.WriteSubsystemQuarantined,
                Message = _writeQuarantineReason ?? "The current session write subsystem is quarantined.",
            });
        }
        if (_pendingJournalResumeTicket is not null)
        {
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.BridgeNotReady,
                Message = "Writes are blocked until the protected gameplay journal proves the resume ticket's durable checkpoint.",
            });
        }
        if (HasPendingRemoteResumeAdoption)
            blockers.Add(new WriteBlocker { Code = BridgeErrorCodes.BridgeNotReady,
                Message = "The exact remote LastExit continuation awaits its first verified Native pre-player idle handoff; writes and primary resave remain blocked." });
        if (!_writesConfigured)
        {
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.WritesDisabled,
                Message = "Writes are disabled by configuration.",
            });
        }

        if (string.Equals(peacefulState, PeacefulModeStates.Unknown, StringComparison.Ordinal))
        {
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.PeacefulModeUnknown,
                Message = "Peaceful mode could not be confirmed.",
            });
        }
        else if (!string.Equals(peacefulState, PeacefulModeStates.ConfirmedPeaceful, StringComparison.Ordinal))
        {
            blockers.Add(new WriteBlocker
            {
                Code = BridgeErrorCodes.PeacefulModeRequired,
                Message = "M0 writes require a peaceful world.",
            });
        }

        return blockers;
    }
}

internal enum CheckpointCreationOperation
{
    OwnedWrite,
    NewWorld,
    ManagedCopyImport,
    ProtectedPrimaryResume,
    OtherResume,
}
