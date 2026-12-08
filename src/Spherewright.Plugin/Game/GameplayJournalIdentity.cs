using System.Security.Cryptography;
using System.Text;
using Spherewright.Contracts.Journals;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

internal static class GameplayJournalIdentity
{
    internal static bool MatchesImportBaseline(OwnedWorldGameplayJournalCheckpoint checkpoint, string copyName, long savedTick) =>
        checkpoint.Version == OwnedWorldGameplayJournalCheckpoint.CurrentVersion
        && checkpoint.JournalId == HashOwnedSaveIdentity(copyName)
        && checkpoint.TrackingMode == GameplayJournalTrackingModes.AttachedExistingSave
        && !checkpoint.HistoricalCoverageComplete && checkpoint.TrackingStartedAtGameTick == savedTick
        && checkpoint.MinimumDurableThroughSequence == 0;

    public static string HashOwnedSaveIdentity(string ownedSaveName)
    {
        using (var sha256 = SHA256.Create())
        {
            var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes($"spherewright-gameplay-journal-v1\n{ownedSaveName}"));
            return BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
        }
    }
}
