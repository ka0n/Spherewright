using Spherewright.Bridge.Core.Safety;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

// Trusted, fixed local root with one writer for the duration of the operation.
// The writer must create the exact destination exclusively, preserve the
// original and all unrelated slots, and return the same flushed handle only
// after positive native completion. Identity selection and writing are
// synchronous on the calling thread. The handle must deny write/delete sharing.
// Null or an exception after entry leaves the outcome unproved.
internal interface IManagedCopyWriter
{
    string SaveRoot { get; }
    FileStream? Save(string exactDestination, Action selectCopyIdentity);
}

internal enum ManagedCopyImportOutcome
{
    Refused,
    Unresolved,
    CompletedUnpublished,
    Published,
}

internal static class ManagedCopyImport
{
    internal static ManagedCopyImportOutcome Execute(ManagedCopyImportStore store, IManagedCopyWriter writer,
        ManagedCopyImportIntent intent, Func<bool, bool> matchesWorld, Action selectCopyIdentity,
        Func<OwnedWorldGameplayJournalCheckpoint> attachJournal,
        Func<OwnedWorldGameplayJournalCheckpoint, string> armTicket,
        Action publishOwnership, out string message)
    {
        var completed = false;
        try
        {
            if (store.Blocker is not null || !ManagedCopyImportStore.IsValidIntent(intent) || !matchesWorld(false))
            {
                message = store.Blocker ?? "The original prepared world or import intent changed.";
                return ManagedCopyImportOutcome.Refused;
            }

            ValidateDestination(writer.SaveRoot, intent.Destination, expectFile: false);
            store.Begin(intent);
            if (!matchesWorld(false))
            {
                store.RetireUnused(intent);
                message = "The original prepared world changed before native entry.";
                return ManagedCopyImportOutcome.Refused;
            }

            using var completedFile = writer.Save(intent.Destination, selectCopyIdentity);
            if (completedFile is null)
                throw new InvalidDataException("The writer did not prove positive native completion.");
            store.RecordNativeCompletion(intent);
            if (!matchesWorld(true) || completedFile.Name != intent.Destination)
                throw new InvalidDataException("The source-to-copy identity transition or held destination is unproved.");

            ValidateDestination(writer.SaveRoot, intent.Destination, expectFile: true);
            using var copy = OwnedSaveRecoveryLease.VerifyCreatedCopy(completedFile, intent.Destination, intent.CopyName);
            if (!copy.IsBoundToIdentity(intent.CopyName) || !copy.Prefix.MatchesExpectedIdentity
                || copy.Prefix.GameTick != intent.SavedTick || copy.Prefix.GameVersion != intent.GameVersion
                || copy.Prefix.Sandbox != intent.Sandbox
                || !GameplayModePolicy.AllowsNormalActions(true, copy.Prefix.Peaceful, copy.Prefix.Sandbox, false, 1))
                throw new InvalidDataException("The held copy did not prove exact import identity, tick, version and eligibility.");
            store.RecordVerifiedCopy(intent, copy.ContentFingerprint);

            var journal = attachJournal();
            if (!GameplayJournalIdentity.MatchesImportBaseline(journal, intent.CopyName, intent.SavedTick))
                throw new InvalidDataException("The import journal did not prove its exact baseline.");
            store.RecordJournalBaseline(intent);
            var ticketDigest = armTicket(journal);
            if (!matchesWorld(true))
                throw new InvalidDataException("The observed copy changed before durable import completion.");
            store.Complete(intent, ticketDigest);
            completed = true;
            publishOwnership();
            message = "The managed copy, journal baseline and protected restart ticket are durable, and the exact world is owned.";
            return ManagedCopyImportOutcome.Published;
        }
        catch (Exception exception)
        {
            if (completed)
            {
                message = "The import completed durably, but live ownership publication was interrupted. Use the existing protected recovery flow.";
                return ManagedCopyImportOutcome.CompletedUnpublished;
            }

            message = store.Blocker is { } blocker ? $"{blocker} ({exception.GetType().Name})"
                : $"The managed-copy import was refused before native entry ({exception.GetType().Name}).";
            return store.Blocker is null ? ManagedCopyImportOutcome.Refused : ManagedCopyImportOutcome.Unresolved;
        }
    }

    internal static void ValidateDestination(string root, string destination, bool expectFile)
    {
        if (!Path.IsPathRooted(root) || root.StartsWith(@"\\", StringComparison.Ordinal)
            || Path.GetFullPath(root) != root || Path.GetDirectoryName(destination) != root)
            throw new InvalidDataException("The exact copy destination must be under the fixed local save root.");
        for (var directory = root; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException("The import save root must have an ordinary directory chain.");
        }

        try
        {
            var attributes = File.GetAttributes(destination);
            if (!expectFile || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidDataException("The generated copy destination is occupied or aliased.");
        }
        catch (FileNotFoundException) when (!expectFile) { }
    }
}
