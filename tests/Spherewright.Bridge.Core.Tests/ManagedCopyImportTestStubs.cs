global using GameData = Spherewright.Plugin.Game.PausedSaveTestWorld;

using Spherewright.Bridge.Core.Safety;
using Spherewright.Contracts.Errors;
using Spherewright.Contracts.Sessions;
using Spherewright.Plugin.RuntimeDescriptor;

namespace UnityEngine
{
    internal static class Object
    {
        internal static T? FindObjectOfType<T>() where T : class => null;
    }
}

namespace Spherewright.Plugin.Game
{
    // Test-only native/session shell for the linked import coordinator. The
    // test writer and a synthetic journal document supply native observations.
    internal sealed class GameLoader { }

    internal static partial class GameMain { internal static bool sandboxToolsEnabled = false; }

    internal sealed partial class GameSessionTracker
    {
        private static readonly Lazy<ManagedCopyImportStore> EmptyImportStore = new(() =>
            new ManagedCopyImportStore(Directory.CreateTempSubdirectory("spherewright-empty-import-").FullName));

        internal const string ManagedCopyWriterUnavailable = "No qualified import writer.";
        internal IManagedCopyWriter? ImportWriterForTest;
        internal bool ManagedCopyWriterAvailable => ImportWriterForTest is not null;
        internal ManagedCopyImportStore ManagedCopyImports => _resumeTickets?.ManagedCopyImports ?? EmptyImportStore.Value;
        internal string WriteHealth => ManagedCopyImports.Blocker is null ? WriteHealthStates.Healthy : WriteHealthStates.Quarantined;
        private WriteBlocker? CreateManagedCopyImportBlocker() => ManagedCopyImports.Blocker is { } message
            ? new WriteBlocker { Code = BridgeErrorCodes.ActionOutcomeUnknown, Message = message } : null;

        internal void BindImportTicketStore(OwnedWorldResumeTicketStore tickets) => _resumeTickets = tickets;

        internal List<WriteBlocker> ImportWriteBlockersForTest() => CreateWriteBlockers(PeacefulModeStates.ConfirmedPeaceful);

        internal bool TryGetCurrentUnownedImportCandidateOnMainThread(string? session, out GameData? data, out string rejection)
        {
            data = session == SessionId && !IsCurrentSessionOwned ? GameMain.data : null;
            rejection = data is null ? "Synthetic prepared session changed." : string.Empty;
            return data is not null;
        }

        internal static string? ObserveImportWorld(GameData data) =>
            CanonicalStateHash.Combine("test-import-world", data.gameName, data.localPlanet?.id);

        internal ManagedCopyImportOutcome ImportManagedCopyOnMainThread(string session, long revision,
            GameData expected, string observedWorld, string copyName, string action, string key, string request,
            Func<string, long, OwnedWorldGameplayJournalCheckpoint> attachJournal,
            out long tick, out string message)
        {
            var intent = new ManagedCopyImportIntent
            {
                ActionId = action, IdempotencyKey = key, RequestFingerprint = request, SessionId = session,
                Revision = revision, SourceIdentity = GameplayJournalIdentity.HashOwnedSaveIdentity(expected.gameName),
                ObservedWorld = observedWorld, CopyName = copyName, Destination = GameSave.SavePath(copyName),
                SavedTick = GameMain.gameTick, PlanetId = expected.localPlanet.id, GameVersion = _resumeTickets.CurrentGameVersion,
                Peaceful = expected.gameDesc.isPeaceMode, Sandbox = expected.gameDesc.isSandboxMode,
            };
            tick = intent.SavedTick;
            bool Matches(bool adopted) => SessionId == session && Revision == revision && ReferenceEquals(GameMain.data, expected)
                && (adopted ? expected.gameName == copyName : ObserveImportWorld(expected) == observedWorld);
            return ManagedCopyImport.Execute(ManagedCopyImports, ImportWriterForTest!, intent, Matches,
                () => expected.gameName = copyName, () => attachJournal(copyName, intent.SavedTick),
                checkpoint => _resumeTickets.ArmFromManagedCopyImport(intent, checkpoint),
                () =>
                {
                    IsCurrentSessionOwned = true;
                    OwnedSaveName = copyName;
                    Revision++;
                }, out message);
        }
    }
}
