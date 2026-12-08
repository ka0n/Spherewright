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
    private string _pendingCreationPath = null!;
    private FlightCheckpointCreation? _pendingCreation;
    private bool _pendingCreationOnDisk;
    private string? _verificationRoot;
    private LargeSaveVerificationWorker? _verifier;

    internal bool HasPendingCreation => _pendingCreationOnDisk || _pendingCreation is not null;

    // Creation and reload are selected on the Unity dispatcher and share this root and worker.
    internal LargeSaveVerificationWorker? GetCheckpointVerifier(string root, out bool rootChanged,
        Func<string, LargeSaveVerificationWorker>? createVerifier = null)
    {
        rootChanged = _verifier is not null
            && !string.Equals(root, _verificationRoot, StringComparison.OrdinalIgnoreCase);
        if (rootChanged || _verifier is not null) return rootChanged ? null : _verifier;
        try
        {
            _verifier = createVerifier is null
                ? LargeSaveVerificationWorker.ForGeneratedSlots(root, GeneratedCheckpointPrefix)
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
            // Presence alone fences restart, including interrupted writes, invalid JSON and unreadable records.
            File.GetAttributes(_pendingCreationPath);
            _pendingCreationOnDisk = true;
        }
        catch (FileNotFoundException) { }
        catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
        {
            _pendingCreationOnDisk = true;
            _logger.LogWarning("Spherewright could not inspect the original checkpoint creation marker.");
        }
    }

    internal void BeginCreation(FlightCheckpointCreation creation)
    {
        if (HasPendingCreation || HasUnreconciledReload)
            throw new InvalidOperationException(PendingCreationBlockerMessage);
        _pendingCreation = creation;

        // CreateNew and flush, before native code can mutate the generated destination.
        // Leave the fence in place if creation of this marker has an uncertain outcome.
        var bytes = new UTF8Encoding(false).GetBytes(PluginJson.Serialize(creation));
        WindowsCurrentUserSecurity.WriteSecureNewFile(_pendingCreationPath, bytes);
    }

    internal void ClearCreation(FlightCheckpointCreation creation)
    {
        if (!ReferenceEquals(_pendingCreation, creation))
            throw new InvalidOperationException("Only the original checkpoint creation can be completed.");
        File.Delete(_pendingCreationPath);
        _pendingCreation = null;
    }

    internal bool TryPersistFreshDeparture(FlightCheckpointCreation creation, OwnedSaveRecoveryLease lease,
        long departureTick, DateTimeOffset expiresAtUtc, out string rejection)
    {
        var ticket = creation.Ticket;
        rejection = "The held first evidence does not match the exact pending checkpoint creation.";
        if (!ReferenceEquals(_pendingCreation, creation) || departureTick < ticket.SavedGameTick
            || ticket.CheckpointFileFingerprint.Length != 0)
            return false;
        ticket.CheckpointFileFingerprint = lease.Fingerprint;
        if (!IsReloadEligible(ticket) || !MatchesCheckpointLease(ticket, lease)
            || !string.Equals(creation.Destination, Path.GetFullPath(GameSave.SavePath(ticket.CheckpointSaveName)),
                StringComparison.OrdinalIgnoreCase))
            return false;
        if (!TryValidatePrimaryCoverage(ticket, out rejection, retireSuperseded: false))
            return false;

        // Seal the fingerprint and the original attempt in one ticket write while
        // the file is held. Restart must ignore this ticket until the fence clears.
        rejection = "The original departure admission expired before the checkpoint could be published.";
        if (DateTimeOffset.UtcNow >= expiresAtUtc) return false;
        BindAttempt(ticket, creation.ActionId, departureTick);
        Persist(ticket);
        if (DateTimeOffset.UtcNow >= expiresAtUtc) return false;

        ClearCreation(creation);
        _currentTicket = ticket;
        _logger.LogInfo("Spherewright persisted the first-evidence checkpoint and its bound departure.");
        rejection = string.Empty;
        return true;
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
