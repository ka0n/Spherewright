using Spherewright.Contracts.Sessions;

namespace UnityEngine
{
    internal static class Object
    {
        internal static T? FindObjectOfType<T>() where T : class => null;
    }
}

namespace Spherewright.Plugin.Game
{
    internal sealed class GameLoader { }
    internal enum EGoalLevel { Off }
    internal static class UniverseGen { internal const int algoVersion = 0; }
    internal sealed class GameDesc
    {
        internal bool isPeaceMode = true;
        internal bool isSandboxMode = false;
        internal float resourceMultiplier = 1f;
        internal EGoalLevel goalLevel;
        internal FakeCombatSettings combatSettings = new();
        internal void SetForNewGame(int algorithm, int seed, int stars, int player, float resources) { }
    }
    internal sealed class FakeCombatSettings { internal void SetDefault() { } }
    internal sealed class GameData
    {
        internal FlightStartTestPlanet? localPlanet = new() { id = 101 };
        internal object? localLoadedPlanetFactory = new();
        internal GameDesc? gameDesc = new();
    }
    internal static partial class DSPGame
    {
        internal static void StartGameSkipPrologue(GameDesc descriptor) =>
            throw new InvalidOperationException("Synthetic test unexpectedly entered the new-world loader.");
    }
    internal static partial class GameMain { internal const bool sandboxToolsEnabled = false; }

    internal sealed partial class GameSessionTracker
    {
        private bool _userSaveImportConfigured = true;
        internal string WriteHealth => Snapshot.WriteHealth;
        private GameData _importCandidateForTest = new();

        internal SessionState DiscloseCheckpointCreationFenceForTest(bool idle)
        {
            _writeHealth = WriteHealth;
            return DiscloseCheckpointCreationFence(new SessionState
                { Capabilities = idle ? CreateIdleCapabilities() : CreateUnownedCapabilities() });
        }

        internal bool TryGetCurrentUnownedImportCandidateOnMainThread(string? sessionId,
            out GameData? candidate, out string rejection)
        { candidate = _importCandidateForTest; rejection = string.Empty; return true; }

        internal bool TryImportCurrentSessionAsOwnedCopyOnMainThread(string sessionId, long revision, GameData data,
            string saveName, string actionId, out long? savedTick, out bool unknown, out string? rejection) =>
            throw new InvalidOperationException("Synthetic test unexpectedly entered the import writer.");
        internal void ExpectNextSessionToBeOwned(string saveName) { }
        internal void CancelExpectedOwnedSession() { }
    }
}
