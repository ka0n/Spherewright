using Spherewright.Contracts.Sessions;

namespace Spherewright.Plugin.Game
{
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
    internal static partial class DSPGame
    {
        internal static void StartGameSkipPrologue(GameDesc descriptor) =>
            throw new InvalidOperationException("Synthetic test unexpectedly entered the new-world loader.");
    }
    internal sealed partial class GameSessionTracker
    {
        private bool _userSaveImportConfigured = true;

        internal SessionState DiscloseCheckpointCreationFenceForTest(bool idle)
        {
            return DiscloseCheckpointCreationFence(new SessionState
            {
                Capabilities = idle ? CreateIdleCapabilities() : CreateUnownedCapabilities(),
                WriteBlockers = CreateRestrictedWriteBlockers(),
            });
        }
        internal void ExpectNextSessionToBeOwned(string saveName) { }
        internal void CancelExpectedOwnedSession() { }
    }
}
