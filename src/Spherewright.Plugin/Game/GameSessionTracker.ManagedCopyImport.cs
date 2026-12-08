using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

internal sealed partial class GameSessionTracker
{
    internal const string ManagedCopyWriterUnavailable =
        "Managed-copy import requires a qualified exclusive native writer. No copy can be dispatched by this build.";

    private readonly IManagedCopyWriter? _managedCopyWriter;

    internal bool ManagedCopyWriterAvailable => _managedCopyWriter is not null;

    internal ManagedCopyImportStore ManagedCopyImports => _resumeTickets.ManagedCopyImports;

    private WriteBlocker? CreateManagedCopyImportBlocker() => ManagedCopyImports.Blocker is { } message
        ? new WriteBlocker { Code = BridgeErrorCodes.ActionOutcomeUnknown, Message = message } : null;

    internal static string? ObserveImportWorld(GameData data) => ObserveImportWorld(data, data.gameName);

    private static string? ObserveImportWorld(GameData data, string sourceName) =>
        string.IsNullOrWhiteSpace(sourceName) || data.gameDesc is not { } descriptor ? null
            : CanonicalStateHash.Combine("managed-copy-source-v1", GameplayJournalIdentity.HashOwnedSaveIdentity(sourceName),
                descriptor.galaxySeed, descriptor.starCount, descriptor.isPeaceMode, descriptor.isSandboxMode,
                descriptor.resourceMultiplier, GameMain.sandboxToolsEnabled, data.localPlanet?.id);

    internal ManagedCopyImportOutcome ImportManagedCopyOnMainThread(string expectedSessionId, long expectedRevision,
        GameData expectedData, string observedWorld, string copyName, string actionId, string idempotencyKey,
        string requestFingerprint, Func<string, long, Func<OwnedWorldGameplayJournalCheckpoint>> captureJournal,
        out long savedTick, out ManagedCopyImport.Verification? verification, out string message)
    {
        verification = null;
        savedTick = GameMain.gameTick;
        if (_managedCopyWriter is null
            || !UserSaveImportSafetyPolicy.IsEnabled(_writesConfigured, _userSaveImportConfigured)
            || WriteHealth != WriteHealthStates.Healthy)
        {
            message = ManagedCopyImports.Blocker ?? ManagedCopyWriterUnavailable;
            return ManagedCopyImportOutcome.Refused;
        }

        if (!TryGetCurrentUnownedImportCandidateOnMainThread(expectedSessionId, out var current, out message)
            || !UserSaveImportSafetyPolicy.MatchesPreparedCandidate(expectedSessionId, _sessionId,
                expectedRevision, _revision, expectedData, current)
            || !string.Equals(observedWorld, ObserveImportWorld(expectedData), StringComparison.Ordinal)
            || expectedData.gameDesc is not { } descriptor || expectedData.localPlanet is not { } planet)
        {
            message = "The exact confirmed world or revision changed before import.";
            return ManagedCopyImportOutcome.Refused;
        }

        var originalName = expectedData.gameName;
        var boundaryTick = GameMain.gameTick;
        savedTick = boundaryTick;
        if (string.Equals(originalName, copyName, StringComparison.OrdinalIgnoreCase))
        {
            message = "The generated copy identity conflicts with the original identity.";
            return ManagedCopyImportOutcome.Refused;
        }

        ManagedCopyImportIntent intent;
        try
        {
            intent = new ManagedCopyImportIntent
            {
                ActionId = actionId,
                IdempotencyKey = idempotencyKey,
                RequestFingerprint = requestFingerprint,
                SessionId = expectedSessionId,
                Revision = expectedRevision,
                SourceIdentity = GameplayJournalIdentity.HashOwnedSaveIdentity(originalName),
                ObservedWorld = observedWorld,
                CopyName = copyName,
                Destination = Path.GetFullPath(GameSave.SavePath(copyName)),
                SavedTick = boundaryTick,
                PlanetId = planet.id,
                GameVersion = _gameVersion,
                Peaceful = descriptor.isPeaceMode,
                Sandbox = descriptor.isSandboxMode,
            };
        }
        catch (Exception exception)
        {
            message = $"The exact managed-copy destination is unavailable ({exception.GetType().Name}).";
            return ManagedCopyImportOutcome.Refused;
        }

        bool MatchesWorld(bool copySelected) =>
            UserSaveImportSafetyPolicy.MatchesPreparedCandidate(expectedSessionId, _sessionId,
                expectedRevision, _revision, expectedData, GameMain.data)
            && GameLoaded && ReferenceEquals(expectedData, _observedData) && !IsCurrentSessionOwned
            && _writeHealth == WriteHealthStates.Healthy && !_flightCheckpoints.HasPendingCreation
            && !_flightCheckpoints.HasUnreconciledReload && _expectedOwnedSaveName is null
            && _expectedResumeTicket is null && _expectedFlightCheckpoint is null && _pendingJournalResumeTicket is null
            && GameMain.gameTick >= boundaryTick && ReferenceEquals(descriptor, expectedData.gameDesc)
            && ReferenceEquals(planet, expectedData.localPlanet) && expectedData.localLoadedPlanetFactory is not null
            && GameplayJournalManager.CanCaptureManagedCopyBaselineOnMainThread()
            && UnityEngine.Object.FindObjectOfType<GameLoader>() is null
            && string.Equals(expectedData.gameName, copySelected ? copyName : originalName, StringComparison.Ordinal)
            && Path.GetFullPath(GameSave.SavePath(copyName)) == intent.Destination
            && ObserveImportWorld(expectedData, originalName) == observedWorld
            && GameplayModePolicy.AllowsNormalActions(true, descriptor.isPeaceMode, descriptor.isSandboxMode,
                GameMain.sandboxToolsEnabled, descriptor.resourceMultiplier);

        var worker = _flightCheckpoints.GetCheckpointVerifier(Path.GetDirectoryName(intent.Destination)!, out var rootChanged);
        if (worker is null)
        {
            message = rootChanged ? FlightCheckpointStore.VerificationRootChangedRecovery
                : "Managed-copy import requires the shared verifier on a supported fixed local save root.";
            return ManagedCopyImportOutcome.Refused;
        }

        return ManagedCopyImport.Start(ManagedCopyImports, _managedCopyWriter, worker, intent, MatchesWorld,
            () =>
            {
                if (!MatchesWorld(false) || GameMain.gameTick != boundaryTick)
                    throw new InvalidOperationException("The native import source or save-boundary tick changed.");
                GameMain.gameName = copyName;
            },
            () => captureJournal(copyName, boundaryTick),
            checkpoint => _resumeTickets.ArmFromManagedCopyImport(intent, checkpoint),
            () =>
            {
                if (!MatchesWorld(true)) throw new InvalidOperationException("The exact copy is no longer observed.");
                _ownedSaveName = copyName;
                _ownedSaveState = OwnedSaveStates.Saved;
                _ownedSaveError = null;
                _ownedSessionStartTick = boundaryTick;
                _lastOwnedSaveGameTick = boundaryTick;
                _lastPlanetId = planet.id;
                _currentFlightCheckpointId = null;
                _currentSessionLoadedFromFlightCheckpoint = false;
                CurrentOwnedSessionStartedAsNewGame = false;
                _revision = expectedRevision + 1;
                _ownedData = expectedData;
            },
            out verification, out message);
    }
}
