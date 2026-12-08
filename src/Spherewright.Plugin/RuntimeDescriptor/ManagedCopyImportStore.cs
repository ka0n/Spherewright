using System.Text;
using System.Text.RegularExpressions;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.Security;
using Spherewright.Plugin.Transport;

namespace Spherewright.Plugin.RuntimeDescriptor;

// One pending import per protected Plugin handoff directory. Like the resume
// store, this is owned by the single Plugin host and called on Unity's thread.
internal sealed class ManagedCopyImportStore
{
    private const int MaximumRecordBytes = 16 * 1024;
    internal const string PendingFileName = "managed-copy-import.pending.json";
    private static readonly Regex GeneratedName = new Regex(
        @"\ASpherewright_Imported_[0-9]{8}_[0-9]{6}_[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Digest = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private readonly string _directory;
    private readonly string _pendingPath;
    private bool _unreadable;

    internal ManagedCopyImportStore(string directory)
    {
        _directory = directory;
        _pendingPath = Path.Combine(directory, PendingFileName);
        ReadPending();
    }

    internal ManagedCopyImportRecord? Pending { get; private set; }

    internal string? Blocker => _unreadable
        ? "The protected managed-copy import fence is unreadable or incomplete. Preserve it for reconciliation."
        : Pending?.Message;

    // A readable fence may coexist with independently authorized, paused
    // opening of an unrelated protected primary. It never authorizes resaving.
    internal bool AllowsSavedPrimaryOpen(string ownedSaveName) =>
        !_unreadable && (Pending is null
            || !string.Equals(Pending.Intent.CopyName, ownedSaveName, StringComparison.OrdinalIgnoreCase));

    internal void Begin(ManagedCopyImportIntent intent)
    {
        if (Blocker is not null || !IsValidIntent(intent))
            throw new InvalidOperationException("The import intent is invalid or a previous import is unresolved.");
        var pending = new ManagedCopyImportRecord { Intent = intent, Stage = ManagedCopyImportStages.NativePending };
        try
        {
            WriteNew(_pendingPath, pending);
            Pending = pending;
        }
        catch
        {
            ReadPending();
            throw;
        }
    }

    internal void RetireUnused(ManagedCopyImportIntent intent)
    {
        RequirePending(intent, ManagedCopyImportStages.NativePending);
        File.Delete(_pendingPath);
        Pending = null;
    }

    internal void RecordNativeCompletion(ManagedCopyImportIntent intent) => Advance(
        intent, ManagedCopyImportStages.NativePending, ManagedCopyImportStages.NativeCompleted);

    internal void RecordVerifiedCopy(ManagedCopyImportIntent intent, string copyFingerprint) => Advance(
        intent, ManagedCopyImportStages.NativeCompleted, ManagedCopyImportStages.CopyVerified, copyFingerprint);

    internal void RecordJournalBaseline(ManagedCopyImportIntent intent) => Advance(
        intent, ManagedCopyImportStages.CopyVerified, ManagedCopyImportStages.JournalReady);

    internal void Complete(ManagedCopyImportIntent intent, string ticketDigest)
    {
        Advance(intent, ManagedCopyImportStages.JournalReady, ManagedCopyImportStages.Complete, ticketDigest: ticketDigest);
        // The atomic rename is the durable commit point. A Complete record
        // still at the pending path continues to fence all import authority.
        File.Move(_pendingPath, CompletedPath(intent.ActionId));
        Pending = null;
    }

    internal ManagedCopyImportRecord? FindCompleted(string actionId)
    {
        if (!Guid.TryParseExact(actionId, "D", out _)) return null;
        try
        {
            var completed = Read(CompletedPath(actionId));
            return completed?.Stage == ManagedCopyImportStages.Complete && completed.Intent.ActionId == actionId
                ? completed : null;
        }
        catch (Exception exception) when (IsReadFailure(exception)) { return null; }
    }

    private string CompletedPath(string actionId) =>
        Path.Combine(_directory, $"managed-copy-import-{actionId}.json");

    private void Advance(ManagedCopyImportIntent intent, string from, string to,
        string? fingerprint = null, string? ticketDigest = null)
    {
        var pending = RequirePending(intent, from);
        var next = new ManagedCopyImportRecord
        {
            Intent = intent,
            Stage = to,
            CopyFingerprint = fingerprint ?? pending.CopyFingerprint,
            TicketDigest = ticketDigest,
        };
        if (!IsValid(next)) throw new InvalidDataException("The import stage evidence is incomplete.");
        var temporary = Path.Combine(_directory, $".managed-copy-import-{Guid.NewGuid():N}.tmp");
        try
        {
            WriteNew(temporary, next);
            File.Replace(temporary, _pendingPath, null, true);
            Pending = next;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (IsReadFailure(exception)) { /* The fixed pending record remains authoritative. */ }
        }
    }

    private ManagedCopyImportRecord RequirePending(ManagedCopyImportIntent intent, string stage)
    {
        if (_unreadable || Pending is not { } pending || pending.Stage != stage
            || !ReferenceEquals(pending.Intent, intent))
            throw new InvalidOperationException("The original import intent and expected stage are required.");
        return pending;
    }

    private void ReadPending()
    {
        try
        {
            if ((File.GetAttributes(_directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                != FileAttributes.Directory)
                throw new InvalidDataException("The protected import record directory is unavailable or aliased.");
            Pending = Read(_pendingPath);
            _unreadable = false;
        }
        catch (Exception exception) when (IsReadFailure(exception))
        {
            Pending = null;
            _unreadable = true;
        }
    }

    private static ManagedCopyImportRecord? Read(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The protected import record must be a regular file.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > MaximumRecordBytes)
            throw new InvalidDataException("The protected import record has an invalid size.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var record = PluginJson.Deserialize<ManagedCopyImportRecord>(reader.ReadToEnd());
        if (!IsValid(record)) throw new InvalidDataException("The protected import record is incomplete.");
        return record;
    }

    private static void WriteNew(string path, ManagedCopyImportRecord record)
    {
        var bytes = new UTF8Encoding(false).GetBytes(PluginJson.Serialize(record));
        if (bytes.Length > MaximumRecordBytes) throw new InvalidDataException("The import record exceeds its bound.");
        WindowsCurrentUserSecurity.WriteSecureNewFile(path, bytes);
    }

    private static bool IsValid(ManagedCopyImportRecord? record)
    {
        if (record is null || record.Version != 1 || !IsValidIntent(record.Intent)) return false;
        return record.Stage switch
        {
            ManagedCopyImportStages.NativePending or ManagedCopyImportStages.NativeCompleted =>
                record.CopyFingerprint is null && record.TicketDigest is null,
            ManagedCopyImportStages.CopyVerified or ManagedCopyImportStages.JournalReady =>
                IsCanonicalDigest(record.CopyFingerprint) && record.TicketDigest is null,
            ManagedCopyImportStages.Complete => IsCanonicalDigest(record.CopyFingerprint) && IsDigest(record.TicketDigest),
            _ => false,
        };
    }

    internal static bool IsValidIntent(ManagedCopyImportIntent? intent) =>
        intent is not null && Guid.TryParseExact(intent.ActionId, "D", out _)
        && Guid.TryParse(intent.IdempotencyKey, out _) && Guid.TryParseExact(intent.SessionId, "D", out _)
        && intent.Revision >= 0 && intent.Revision < long.MaxValue && intent.SavedTick >= 0 && intent.PlanetId > 0
        && intent.Peaceful && intent.Sandbox.HasValue
        && (intent.GameVersion == OwnedWorldVersionCompatibilityPolicy.SourceVersion
            || OwnedWorldVersionCompatibilityPolicy.IsResearchedTarget(intent.GameVersion))
        && IsDigest(intent.SourceIdentity) && IsCanonicalDigest(intent.ObservedWorld) && IsCanonicalDigest(intent.RequestFingerprint)
        && intent.CopyName is not null && GeneratedName.IsMatch(intent.CopyName)
        && intent.SourceIdentity != GameplayJournalIdentity.HashOwnedSaveIdentity(intent.CopyName)
        && !string.IsNullOrWhiteSpace(intent.Destination)
        && Path.IsPathRooted(intent.Destination) && Path.GetFullPath(intent.Destination) == intent.Destination
        && Path.GetFileName(intent.Destination) == intent.CopyName + ".dsv";

    private static bool IsDigest(string? value) => value is not null && Digest.IsMatch(value);

    private static bool IsCanonicalDigest(string? value) =>
        value is not null && value.StartsWith("sha256:", StringComparison.Ordinal) && IsDigest(value.Substring(7));

    private static bool IsReadFailure(Exception exception) => exception is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or NotSupportedException or Newtonsoft.Json.JsonException
        or System.ComponentModel.Win32Exception or System.Security.SecurityException;
}

internal sealed class ManagedCopyImportIntent
{
    public string ActionId { get; set; } = "";
    public string IdempotencyKey { get; set; } = "";
    public string RequestFingerprint { get; set; } = "";
    public string SessionId { get; set; } = "";
    public long Revision { get; set; } = -1;
    public string SourceIdentity { get; set; } = "";
    public string ObservedWorld { get; set; } = "";
    public string CopyName { get; set; } = "";
    public string Destination { get; set; } = "";
    public long SavedTick { get; set; } = -1;
    public int PlanetId { get; set; }
    public string GameVersion { get; set; } = "";
    public bool Peaceful { get; set; }
    public bool? Sandbox { get; set; }
}

internal static class ManagedCopyImportStages
{
    internal const string NativePending = "native_pending";
    internal const string NativeCompleted = "native_completed";
    internal const string CopyVerified = "copy_verified";
    internal const string JournalReady = "journal_ready";
    internal const string Complete = "complete";
}

internal sealed class ManagedCopyImportRecord
{
    [Newtonsoft.Json.JsonProperty(Required = Newtonsoft.Json.Required.Always)]
    public int Version { get; set; } = 1;
    public ManagedCopyImportIntent Intent { get; set; } = null!;
    public string Stage { get; set; } = "";
    public string? CopyFingerprint { get; set; }
    public string? TicketDigest { get; set; }

    internal string Message => Stage switch
    {
        ManagedCopyImportStages.NativePending => "Managed-copy import has an unresolved native save boundary.",
        ManagedCopyImportStages.NativeCompleted => "Managed-copy import has no accepted held-copy evidence.",
        ManagedCopyImportStages.CopyVerified => "Managed-copy import has no confirmed durable journal baseline.",
        _ => "Managed-copy import has no confirmed durable completion. Journal or ticket publication may have occurred.",
    };
}
