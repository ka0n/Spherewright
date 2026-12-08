using System.Text;
using Spherewright.Bridge.Core.Safety;
using Spherewright.Plugin.Game;
using Spherewright.Plugin.Security;
using Spherewright.Plugin.Transport;

namespace Spherewright.Plugin.RuntimeDescriptor;

internal sealed partial class FlightCheckpointStore
{
    internal const string PendingCreationBlockerMessage =
        "The original pre-flight checkpoint creation requires reconciliation before any new write.";
    internal const string VerificationRootChangedRecovery =
        "Reconcile outstanding requests and leases, then reinitialize the shared checkpoint store and verifier through a controlled Plugin host restart.";
    private const int PendingCreationMaximumBytes = 16 * 1024;
    private string _pendingCreationPath = null!;
    private FlightCheckpointCreation? _pendingCreation;
    private string? _pendingCreationJson;
    private string? _pendingCreationOwnedIdentity;
    private bool _pendingCreationOnDisk;
    private string? _verificationRoot;
    private LargeSaveVerificationWorker? _verifier;

    internal bool HasPendingCreation => _pendingCreationOnDisk || _pendingCreation is not null;

    // Both checkpoint routes and managed-copy import share this root and worker.
    internal LargeSaveVerificationWorker? GetCheckpointVerifier(string root, out bool rootChanged,
        Func<string, LargeSaveVerificationWorker>? createVerifier = null)
    {
        rootChanged = _verifier is not null
            && !string.Equals(root, _verificationRoot, StringComparison.OrdinalIgnoreCase);
        if (rootChanged || _verifier is not null) return rootChanged ? null : _verifier;
        try
        {
            _verifier = createVerifier is null
                ? new LargeSaveVerificationWorker(root, GeneratedCheckpointPrefix, afterFirstChunk: null,
                    includeManagedCopies: true)
                : createVerifier(root);
            _verificationRoot = root;
        }
        catch (Exception exception) when (exception is ArgumentException || exception is NotSupportedException)
        {
            // Existing bounded verification remains available on unsupported roots and platforms.
        }

        return _verifier;
    }

    private void InitializePendingCreation(string handoffDirectory)
    {
        _pendingCreationPath = Path.Combine(handoffDirectory, "flight-checkpoint-creation.pending.json");
        try
        {
            // Even an unreadable or partial record fences restart. Its identity
            // can only narrow the fence for independently authorized primary resume.
            var record = PluginJson.Deserialize<FlightCheckpointCreation>(ReadPendingCreation());
            _pendingCreationOnDisk = true;
            if (record?.Ticket is { } ticket && ticket.Version == TicketVersion && ticket.GameVersion == _gameVersion
                && Guid.TryParseExact(ticket.CheckpointId, "N", out _)
                && ticket.CheckpointSaveName == GeneratedCheckpointPrefix + ticket.CheckpointId
                && Path.GetFileName(record.Destination) == ticket.CheckpointSaveName + ".dsv"
                && Guid.TryParse(record.ActionId, out _) && Guid.TryParse(record.IdempotencyKey, out _)
                && !string.IsNullOrWhiteSpace(ticket.SourceSessionId) && ticket.SourceRevision > 0
                && ticket.SavedGameTick >= 0)
                _pendingCreationOwnedIdentity = ticket.OwnedSaveName;
        }
        catch (FileNotFoundException) { }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
            || exception is ArgumentException || exception is Newtonsoft.Json.JsonException)
        {
            _pendingCreationOnDisk = true;
            _logger.LogWarning("Spherewright could not inspect the original checkpoint creation marker.");
        }
    }

    private string ReadPendingCreation()
    {
        using var stream = new FileStream(_pendingCreationPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > PendingCreationMaximumBytes)
            throw new InvalidDataException("The checkpoint creation marker exceeds its read bound.");
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    internal bool OwnsPendingCreation(FlightCheckpointCreation creation) => ReferenceEquals(_pendingCreation, creation);

    internal bool AllowsPendingCreationPrimaryResume(string ownedSaveName) =>
        !string.IsNullOrWhiteSpace(ownedSaveName)
        && string.Equals(ownedSaveName, _pendingCreationOwnedIdentity, StringComparison.Ordinal);

    internal void BeginCreation(FlightCheckpointCreation creation)
    {
        if (HasPendingCreation || HasUnreconciledReload)
            throw new InvalidOperationException(PendingCreationBlockerMessage);
        var json = PluginJson.Serialize(creation);
        var bytes = new UTF8Encoding(false).GetBytes(json);
        if (bytes.Length > PendingCreationMaximumBytes)
            throw new InvalidDataException("The checkpoint creation marker exceeds its write bound.");
        _pendingCreation = creation;
        _pendingCreationJson = json;

        try
        {
            // CreateNew and flush, before native code can mutate the generated destination.
            WindowsCurrentUserSecurity.WriteSecureNewFile(_pendingCreationPath, bytes);
            _pendingCreationOwnedIdentity = creation.Ticket.OwnedSaveName;
        }
        catch
        {
            // A proved absent marker, before native entry, carries no effects to reconcile.
            if (PendingCreationMarkerIsAbsent()) ForgetPendingCreation();
            throw;
        }
    }

    private bool PendingCreationMarkerIsAbsent()
    {
        try { File.GetAttributes(_pendingCreationPath); }
        catch (FileNotFoundException) { return true; }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
        return false;
    }

    private void ForgetPendingCreation()
    {
        _pendingCreation = null;
        _pendingCreationJson = null;
        _pendingCreationOwnedIdentity = null;
    }

    internal void ClearUnusedCreation(FlightCheckpointCreation creation) => ClearCreation(creation);

    internal bool TryRetireUnpublishedCreation(FlightCheckpointCreation creation, OwnedSaveRecoveryLease lease)
    {
        if (!MatchesFreshCreationLease(creation, lease)) return false;
        // The positively completed save is independently verified. Nothing
        // published or entered native flight. Leave the orphan file untouched.
        ClearCreation(creation);
        return true;
    }

    private void ClearCreation(FlightCheckpointCreation creation)
    {
        if (!OwnsPendingCreation(creation) || ReadPendingCreation() != _pendingCreationJson)
            throw new InvalidDataException("Only the exact original checkpoint creation marker can be cleared.");
        File.Delete(_pendingCreationPath);
        ForgetPendingCreation();
    }

    private bool MatchesFreshCreationLease(FlightCheckpointCreation creation, OwnedSaveRecoveryLease lease)
    {
        var ticket = creation.Ticket;
        return OwnsPendingCreation(creation)
            && lease.IsBoundToIdentity(ticket.OwnedSaveName) && lease.Prefix.MatchesExpectedIdentity
            && lease.Prefix.GameTick == ticket.SavedGameTick && lease.Prefix.Peaceful
            && lease.Prefix.GameVersion == _gameVersion && ticket.GameVersion == _gameVersion
            && string.Equals(creation.Destination, Path.GetFullPath(GameSave.SavePath(ticket.CheckpointSaveName)),
                StringComparison.OrdinalIgnoreCase);
    }

    internal bool TryPublishFreshCheckpoint(FlightCheckpointCreation creation, OwnedSaveRecoveryLease lease,
        DateTimeOffset expiresAtUtc, out string rejection)
    {
        var ticket = creation.Ticket;
        rejection = "The held first evidence does not match the exact pending checkpoint creation.";
        if (ticket.CheckpointFileFingerprint.Length != 0 || !MatchesFreshCreationLease(creation, lease))
            return false;
        ticket.CheckpointFileFingerprint = lease.Fingerprint;
        if (!IsReloadEligible(ticket)) return false;
        if (!TryValidatePrimaryCoverage(ticket, out rejection, retireSuperseded: false))
            return false;

        // Publish the exact checkpoint and its action association before arming
        // native entry. A bound action ID with no attempt tick proves no arm.
        rejection = "The original departure admission expired before the checkpoint could be published.";
        if (DateTimeOffset.UtcNow >= expiresAtUtc) return false;
        ticket.LastAttemptActionId = creation.ActionId;
        Persist(ticket);
        ClearCreation(creation);
        _currentTicket = ticket;
        rejection = string.Empty;
        return true;
    }

    internal bool TryArmPublishedFreshDeparture(string checkpointId, string actionId, long gameTick, out string rejection)
    {
        var ticket = CurrentTicket;
        rejection = "Only the exact unarmed published checkpoint can be armed for the original action.";
        if (ticket is null || ticket.CheckpointId != checkpointId || ticket.LastAttemptActionId != actionId
            || ticket.VoyagerJourneyId is not null || ticket.LastAttemptStartedAtGameTick.HasValue)
            return false;
        return TryMarkAttemptStarted(checkpointId, actionId, gameTick, out rejection);
    }

    internal bool TryDisarmUnenteredFreshDeparture(string checkpointId, string actionId, out string rejection)
    {
        var ticket = _currentTicket;
        rejection = "The exact published departure arm has changed.";
        if (ticket is null || ticket.CheckpointId != checkpointId || ticket.LastAttemptActionId != actionId
            || ticket.VoyagerJourneyId is not null || !IsAttemptInFlight(ticket) || ticket.ReloadPending)
            return false;

        ticket.LastAttemptStartedAtGameTick = null;
        return TryPersistLifecycle(ticket, "record that the original fresh departure did not enter native flight", out rejection);
    }
}

internal sealed class FlightCheckpointCreation
{
    public FlightCheckpointCreation(FlightCheckpointTicket ticket, string destination,
        string actionId, string idempotencyKey, long sessionGeneration)
    {
        Ticket = ticket;
        Destination = destination;
        ActionId = actionId;
        IdempotencyKey = idempotencyKey;
        SessionGeneration = sessionGeneration;
    }

    public FlightCheckpointTicket Ticket { get; }
    public string Destination { get; }
    public string ActionId { get; }
    public string IdempotencyKey { get; }
    public long SessionGeneration { get; }
}
