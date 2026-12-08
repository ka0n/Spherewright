using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Actions;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Contracts.Celestial;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

// TEST ONLY. The production start methods/store are linked. These native and
// session substitutes prove ordering/identity, never Unity flight or real saves.
internal static partial class GameMain
{
    internal static long gameTick;
    internal static string? gameName;
    internal static FlightStartTestPlanet localPlanet = new();
    internal static FlightStartTestPlayer mainPlayer = new();
}

internal sealed partial class FlightStartTestPlanet { internal int id; internal object? factory; }
internal sealed partial class FlightStartTestPlayer
{
    internal FlightStartTestController controller = new();
    internal TestPackage? package = new();
}
internal sealed partial class FlightStartTestController { internal FlightStartTestBuild actionBuild = new(); }
internal sealed class FlightStartTestBuild
{
    private EBlueprintMode _blueprintMode;
    internal Action? BeforeBlueprintModeChange;
    internal EBlueprintMode blueprintMode
    {
        get => _blueprintMode;
        set { BeforeBlueprintModeChange?.Invoke(); _blueprintMode = value; }
    }
}
internal enum EBlueprintMode { None, Build }

internal static partial class GameSave
{
    internal static int FlightStartSaveCalls;
    internal static Func<string, bool>? FlightStartSave;
    internal static bool SaveCurrentGame(string name)
    {
        FlightStartSaveCalls++;
        return FlightStartSave?.Invoke(name) ?? false;
    }
}

internal sealed partial class GameSessionTracker
{
    internal string? FlightStartCheckpointId;
    internal bool FlightStartLoadedFromCheckpoint;
    internal Action<FlightCheckpointTicket>? AfterFlightStartCheckpointMarked;

    internal bool MatchesFreshFlightEvidenceSession(string sessionId, long? generation) =>
        IsCurrentSessionOwned && Snapshot.SessionId == sessionId && generation == CheckpointVerificationGeneration;

    internal void MarkCurrentSessionFlightCheckpoint(FlightCheckpointTicket ticket, bool afterActionStart = false)
    {
        if (!IsCurrentSessionOwned || Snapshot.SessionId != ticket.SourceSessionId
            || Snapshot.SaveName != ticket.OwnedSaveName || Snapshot.Revision != ticket.SourceRevision + (afterActionStart ? 1 : 0)
            || GameMain.localPlanet.id != ticket.OriginPlanetId || GameMain.gameTick < ticket.SavedGameTick)
            throw new InvalidOperationException("Synthetic session does not match the completed checkpoint.");
        FlightStartCheckpointId = ticket.CheckpointId;
        FlightStartLoadedFromCheckpoint = false;
        AfterFlightStartCheckpointMarked?.Invoke(ticket);
    }

    // Preserve the production distinction which triggered the bug: a newly
    // marked, non-recovered ticket is not reusable until revision advances.
    internal bool CanReuseFlightCheckpointForCurrentSession(FlightCheckpointTicket ticket)
    {
        if (!IsCurrentSessionOwned || Snapshot.SaveName != ticket.OwnedSaveName
            || FlightStartCheckpointId != ticket.CheckpointId || GameMain.localPlanet.id != ticket.OriginPlanetId)
            return false;
        return FlightStartLoadedFromCheckpoint
            ? Snapshot.Revision == 1 && GameMain.gameTick >= ticket.SavedGameTick
            : Snapshot.SessionId == ticket.SourceSessionId && Snapshot.Revision == ticket.SourceRevision + 1
                && GameMain.gameTick >= ticket.SavedGameTick;
    }
}

internal sealed partial class NormalGameActionCoordinator
{
    private readonly FlightCheckpointStore _flightCheckpoints = null!;
    private readonly GameSessionTracker _sessions = null!;
    internal int NativeFlightEntries;
    internal Action? BeforeNativeFlightEntry;
    internal NormalGameActionCoordinator() { }
    internal NormalGameActionCoordinator(FlightCheckpointStore store, GameSessionTracker sessions)
    { _flightCheckpoints = store; _sessions = sessions; }
    internal void StartVoyagerForTest(ActionRecord action) => StartVoyagerFlightOnMainThread(action);
    private readonly IdempotencyCache<NormalActionCommitResult> _idempotency = new(8, TimeSpan.FromMinutes(1));
    private readonly BoundedActionHistory<ActionRecord> _actions = new(8, TimeSpan.FromMinutes(1), action => action.Terminal, action => action.OriginalOutcomeMessage is not null);
    internal Func<BridgeError?>? RevalidateDepartureForTest;
    internal ActionRecord StartSameStarForTest(ActionRecord action)
    {
        if (ReadNormalCommitReplay(action.SessionId, action.IdempotencyKey, "flight-start") is { Value: { } replay })
        {
            AssertReplayForTest(replay);
            return _actions.TryGetValue(replay.ActionId, out var original) ? original!
                : throw new InvalidOperationException("The original synthetic action is unavailable.");
        }
        if (_flightCheckpoints.HasPendingCreation)
            throw new InvalidOperationException(FlightCheckpointStore.PendingCreationBlockerMessage);
        action.StartedAtGameTick = GameMain.gameTick;
        if (!_idempotency.TryAdd(action.SessionId, action.IdempotencyKey, "flight-start", CreateCommitResult(action, false)))
            throw new InvalidOperationException("Synthetic idempotency registration failed.");
        _actions.Add(action.ActionId, action);
        StartInterplanetaryFlightOnMainThread(action);
        _sessions.Snapshot.Revision++;
        return action;
    }
    internal LargeSaveVerificationWorker.Request? PendingRequestForTest(ActionRecord action) => action.PendingCheckpoint?.Request;
    internal void PumpDepartureForTest(ActionRecord action)
    {
        if (action.PendingCheckpoint is not { } pending) return;
        _sessions.Snapshot.WriteBlockers.Add(new WriteBlocker
        {
            Code = BridgeErrorCodes.ServerBusy,
            Message = FlightCheckpointStore.PendingCreationBlockerMessage,
        });
        try { CompleteFreshFlightCheckpointOnMainThread(action, pending); }
        finally { _sessions.Snapshot.WriteBlockers.RemoveAt(_sessions.Snapshot.WriteBlockers.Count - 1); }
    }
    private static void AssertReplayForTest(NormalActionCommitResult replay)
    {
        if (!replay.IdempotentReplay || !replay.Accepted)
            throw new InvalidOperationException("The production replay result did not retain the original accepted action.");
    }

    internal ActionResultSnapshot SnapshotDepartureForTest(ActionRecord action)
    {
        var result = new ActionResultSnapshot
        {
            ActionId = action.ActionId, State = action.State, CompletedAtGameTick = action.CompletedAtGameTick,
            Message = action.Message, Terminal = action.Terminal, RecoveryRequired = action.RecoveryRequired,
        };
        AppendActionSnapshotInventory(action, result);
        return result;
    }

    internal static (bool Launch, bool Flight) WatchdogsForTest(ActionRecord action, long tick) =>
        (FlightLaunchTimedOut(action, tick), FlightTimedOut(action, tick));

    internal void CancelDepartureForTest(ActionRecord action)
    {
        if (action.PendingCheckpoint is { } pending)
            CancelFreshFlightCheckpoint(action, pending, "Synthetic game lifecycle cancellation.");
    }
    internal static void SetDepartureDeadlineForTest(ActionRecord action, DateTimeOffset deadline)
    {
        var pending = action.PendingCheckpoint!;
        action.PendingCheckpoint = new PendingFlightCheckpoint(pending.Creation, pending.Request, deadline);
    }
    private BridgeError? RevalidateInterplanetaryFlightPlanOnMainThread(NormalActionPlanPayload plan) =>
        RevalidateDepartureForTest?.Invoke();
    private static Dictionary<int, int> CaptureInventory(FlightStartTestPlayer player) =>
        player.package?.grids.Where(grid => grid.itemId > 0 && grid.count > 0)
            .GroupBy(grid => grid.itemId).ToDictionary(group => group.Key, group => group.Sum(grid => grid.count))
        ?? new Dictionary<int, int>();

    private static int GetCount(Dictionary<int, int> inventory, int itemId) =>
        inventory.TryGetValue(itemId, out var count) ? count : 0;

    internal void LaunchBoundForTest(ActionRecord action) => LaunchInterplanetaryFlightFromBoundCheckpointOnMainThread(action);
    private void InitializeVoyagerFlightNavigationOnMainThread(ActionRecord action) => action.VoyagerPhase = "checkpoint";
    private void CaptureVoyagerReadback(ActionRecord action) { }
    private void RequestVoyagerStop(ActionRecord action, string reason) => Fail(action, reason);
    private void Fail(ActionRecord action, string message)
    { action.State = NormalActionStates.ActionFailed; action.Message = message; action.Terminal = true; }
    private void EnterNativeFlight(FlightStartTestPlayer player)
    { BeforeNativeFlightEntry?.Invoke(); NativeFlightEntries++; }

    internal sealed class ActionRecord
    {
        internal string ActionId = Guid.NewGuid().ToString("D");
        internal string IdempotencyKey = Guid.NewGuid().ToString("D");
        internal DateTimeOffset PreparedExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(25);
        internal PendingFlightCheckpoint? PendingCheckpoint;
        internal string? OriginalOutcomeMessage;
        internal long StartedAtGameTick;
        internal long? CompletedAtGameTick;
        internal long? FreshCheckpointGeneration;
        internal bool FreshFlightTerminalEvidence;
        internal long? FlightControlStartedAtGameTick;
        internal bool RecoveryRequired;
        internal Dictionary<int, int> BeforeInventory = new();
        internal Dictionary<int, int>? AfterInventory;
        internal string SessionId = string.Empty;
        internal int PlanetId;
        internal string State = NormalActionStates.Executing;
        internal string Message = string.Empty;
        internal string ActionKind = string.Empty;
        internal bool Terminal;
        internal string? FlightCheckpointId;
        internal string? FlightCheckpointReloadToken;
        internal long? FlightCheckpointGameTick;
        internal double FlightBestDistance;
        internal long FlightBestDistanceAtGameTick;
        internal long FlightLastControlGameTick;
        internal long FlightDestinationContactAtGameTick;
        internal long FlightStableLandingAtGameTick;
        internal bool VoyagerNativeLaunchStarted;
        internal long VoyagerDeadlineGameTick;
        internal string VoyagerPhase = string.Empty;
        internal VoyagerJourneyRecord? VoyagerJourney;
        internal NormalActionPlanPayload Plan = new();
    }

    internal sealed partial class NormalActionPlanPayload
    {
        internal int PlanetId;
        internal int DestinationPlanetId;
        internal double EstimatedDistance = 1_000_000d;
        internal long EstimatedTicks = 10_000;
        internal string PlayerStateHash = "synthetic-player";
        internal string StarSystemStateHash = "synthetic-catalogue";
        internal string? GasAtmosphereMode;
        internal VoyagerRouteBudgetSnapshot? VoyagerBudget;
        internal PreviewVoyagerRouteRequest? VoyagerRequest;
        internal string? VoyagerJourneyId;
        internal bool VoyagerReturnLeg;
    }
}
