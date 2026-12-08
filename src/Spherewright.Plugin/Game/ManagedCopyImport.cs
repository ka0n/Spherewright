using Spherewright.Bridge.Core.Safety;
using Spherewright.Plugin.RuntimeDescriptor;

namespace Spherewright.Plugin.Game;

// Trusted, fixed local root with one writer for the duration of the operation.
// The writer must create the exact destination exclusively, preserve the
// original and all unrelated slots, and return the same flushed handle only
// after positive native completion. Identity selection and writing are
// synchronous on the calling thread. The handle must deny write/delete sharing.
// The writer closes its handles on null or exception, which leaves the outcome
// unproved after entry. A positive return transfers disposal to the caller.
internal interface IManagedCopyWriter
{
    string SaveRoot { get; }
    FileStream? Save(string exactDestination, Action selectCopyIdentity);
}

internal enum ManagedCopyImportOutcome
{
    Refused,
    Verifying,
    Unresolved,
    CompletedUnpublished,
    Published,
}

internal static class ManagedCopyImport
{
    internal static ManagedCopyImportOutcome Start(ManagedCopyImportStore store, IManagedCopyWriter writer,
        LargeSaveVerificationWorker worker, ManagedCopyImportIntent intent, Func<bool, bool> matchesWorld,
        Action selectCopyIdentity, Func<Func<OwnedWorldGameplayJournalCheckpoint>> captureJournal,
        Func<OwnedWorldGameplayJournalCheckpoint, string> armTicket,
        Action publishOwnership, out Verification? verification, out string message,
        CancellationToken cancellation = default, TimeSpan? maximumAge = null)
    {
        verification = null;
        FileStream? completedFile = null;
        try
        {
            if (store.Blocker is not null || !ManagedCopyImportStore.IsValidIntent(intent) || !matchesWorld(false))
            {
                message = store.Blocker ?? "The original prepared world or import intent changed.";
                return ManagedCopyImportOutcome.Refused;
            }

            ValidateDestination(writer.SaveRoot, intent.Destination, expectFile: false);
            using var admission = worker.TryReserveManagedCopy(intent.Destination, intent.CopyName, intent.SavedTick, intent.ActionId);
            if (admission is null)
            {
                message = "The shared save verifier has no import capacity. No native save was attempted.";
                return ManagedCopyImportOutcome.Refused;
            }
            cancellation.ThrowIfCancellationRequested();
            store.Begin(intent);
            if (cancellation.IsCancellationRequested || !matchesWorld(false))
            {
                store.RetireUnused(intent);
                message = "The original prepared world changed before native entry.";
                return ManagedCopyImportOutcome.Refused;
            }

            completedFile = writer.Save(intent.Destination, selectCopyIdentity);
            if (completedFile is null)
                throw new InvalidDataException("The writer did not prove positive native completion.");
            store.RecordNativeCompletion(intent);
            if (!matchesWorld(true))
                throw new InvalidDataException("The source-to-copy identity transition is unproved.");

            var persistBaseline = captureJournal();
            using var receipt = new CompletedManagedCopySave(intent.ActionId, intent.Destination, intent.CopyName,
                intent.GameVersion, intent.SavedTick, intent.Sandbox!.Value, completedFile);
            completedFile = null; // The receipt owns the original writer handle until the worker takes it.
            var request = admission.Start(receipt, cancellation, maximumAge ?? LargeSaveVerificationWorker.MaximumAge);
            verification = new Verification(request, store, intent, matchesWorld, persistBaseline, armTicket, publishOwnership);
            message = "The original native save completed. Its held file is being verified before ownership publication.";
            return ManagedCopyImportOutcome.Verifying;
        }
        catch (Exception exception)
        {
            message = store.Blocker is { } blocker ? $"{blocker} ({exception.GetType().Name})"
                : $"The managed-copy import was refused before native entry ({exception.GetType().Name}).";
            return store.Blocker is null ? ManagedCopyImportOutcome.Refused : ManagedCopyImportOutcome.Unresolved;
        }
        finally { completedFile?.Dispose(); }
    }

    // The main-thread operation retains Unity binding and the immutable journal
    // baseline. The worker receives only the scalar receipt and its held handle.
    internal sealed class Verification : IDisposable
    {
        private readonly LargeSaveVerificationWorker.Request _request;
        private readonly ManagedCopyImportStore _store;
        private readonly ManagedCopyImportIntent _intent;
        private readonly Func<bool, bool> _matchesWorld;
        private readonly Func<OwnedWorldGameplayJournalCheckpoint> _persistBaseline;
        private readonly Func<OwnedWorldGameplayJournalCheckpoint, string> _armTicket;
        private readonly Action _publishOwnership;

        internal Verification(LargeSaveVerificationWorker.Request request, ManagedCopyImportStore store,
            ManagedCopyImportIntent intent, Func<bool, bool> matchesWorld,
            Func<OwnedWorldGameplayJournalCheckpoint> persistBaseline,
            Func<OwnedWorldGameplayJournalCheckpoint, string> armTicket, Action publishOwnership)
        {
            _request = request;
            _store = store;
            _intent = intent;
            _matchesWorld = matchesWorld;
            _persistBaseline = persistBaseline;
            _armTicket = armTicket;
            _publishOwnership = publishOwnership;
        }

        internal Task Completion => _request.Completion;
        internal long SavedTick => _intent.SavedTick;

        internal ManagedCopyImportOutcome FinishOnMainThread(out string message)
        {
            var completed = false;
            try
            {
                // The caller observes completion before finishing. This also
                // observes faulted tasks without blocking the Unity dispatcher.
                if (!Completion.IsCompleted)
                    throw new InvalidOperationException("The original verification has not finished.");
                Completion.GetAwaiter().GetResult();
                using var copy = _request.Take(_ => _matchesWorld(true));
                if (copy is null || !copy.IsBoundToPath(_intent.Destination) || !copy.IsBoundToIdentity(_intent.CopyName))
                    throw new InvalidDataException("The original held proof expired or the live copy changed.");
                _store.RecordVerifiedCopy(_intent, copy.ContentFingerprint);

                var journal = _persistBaseline();
                if (!GameplayJournalIdentity.MatchesImportBaseline(journal, _intent.CopyName, _intent.SavedTick))
                    throw new InvalidDataException("The import journal did not prove its exact historical baseline.");
                _store.RecordJournalBaseline(_intent);
                var ticketDigest = _armTicket(journal);
                if (!_matchesWorld(true))
                    throw new InvalidDataException("The observed copy changed before durable import completion.");
                _store.Complete(_intent, ticketDigest);
                completed = true;
                _publishOwnership();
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

                message = $"{_store.Blocker ?? "The original managed-copy import requires reconciliation."} ({exception.GetType().Name})";
                return ManagedCopyImportOutcome.Unresolved;
            }
        }

        public void Dispose() => _request.Dispose();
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
