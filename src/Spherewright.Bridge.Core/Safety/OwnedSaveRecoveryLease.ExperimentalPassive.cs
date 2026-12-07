using System.Diagnostics;

namespace Spherewright.Bridge.Core.Safety;

public sealed partial class OwnedSaveRecoveryLease
{
    /// <summary>Experimental only. The existing recovery entry points and limits are unchanged.</summary>
    public static ExperimentalPassiveSaveLease OpenExperimentalPassive(string path, string protectedIdentity,
        long? expectedTick = null, string? expectedContentFingerprint = null)
    {
        var timer = Stopwatch.StartNew();
        var lease = Open(path, protectedIdentity);
        try
        {
            if (expectedTick.HasValue && expectedTick.Value != lease.Prefix.GameTick)
                throw new InvalidDataException("The saved tick is stale.");
            if (expectedContentFingerprint is not null
                && !string.Equals(expectedContentFingerprint, lease.ContentFingerprint, StringComparison.Ordinal))
                throw new InvalidDataException("The saved content fingerprint is stale.");

            var traversal = Stopwatch.StartNew();
            ExperimentalPassiveSaveLayout.RequirePassive(lease._stream, lease.Prefix, timer);
            return new ExperimentalPassiveSaveLease(lease, traversal.Elapsed);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public sealed class ExperimentalPassiveSaveLease : IDisposable
    {
        private readonly OwnedSaveRecoveryLease _lease;

        internal ExperimentalPassiveSaveLease(OwnedSaveRecoveryLease lease, TimeSpan traversalElapsed)
        {
            _lease = lease;
            TraversalElapsed = traversalElapsed;
        }

        public OwnedSavePrefixEvidence Prefix => _lease.Prefix;
        public string ContentFingerprint => _lease.ContentFingerprint;
        public TimeSpan TraversalElapsed { get; }
        public bool MatchesEmbeddedIdentity(string identity) => _lease.MatchesEmbeddedIdentity(identity);
        public void Dispose() => _lease.Dispose();
    }
}
