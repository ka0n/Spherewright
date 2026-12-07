using System.Diagnostics;

namespace Spherewright.Bridge.Core.Safety;

public sealed partial class OwnedSaveRecoveryLease
{
    /// <summary>
    /// Observes bounded mode evidence and full byte identity. This does not establish native save validity,
    /// loadability or authority. Operation-specific pairing is a separate, mandatory consumer check.
    /// </summary>
    public static ExperimentalPassiveSaveLease OpenExperimentalPassive(string path, string protectedIdentity)
    {
        var timer = Stopwatch.StartNew();
        var lease = Open(path, protectedIdentity);
        try
        {
            return ObservePassive(lease, () =>
            {
                if (timer.Elapsed >= TimeSpan.FromSeconds(2))
                    throw new InvalidDataException("Combined verification exceeded the two-second work budget.");
            });
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private static ExperimentalPassiveSaveLease ObservePassive(OwnedSaveRecoveryLease lease, Action checkBudget)
    {
        var traversal = Stopwatch.StartNew();
        var descriptor = ExperimentalPassiveSaveLayout.RequirePassive(lease._stream, lease.Prefix, checkBudget);
        return new ExperimentalPassiveSaveLease(lease, descriptor, traversal.Elapsed);
    }

    public sealed class ExperimentalPassiveSaveLease : IDisposable
    {
        private readonly OwnedSaveRecoveryLease _lease;
        private int _disposed;

        internal ExperimentalPassiveSaveLease(OwnedSaveRecoveryLease lease, string descriptorFingerprint,
            TimeSpan traversalElapsed)
        {
            _lease = lease;
            DescriptorFingerprint = descriptorFingerprint;
            TraversalElapsed = traversalElapsed;
        }

        public OwnedSavePrefixEvidence Prefix => _lease.Prefix;
        public string ContentFingerprint => _lease.ContentFingerprint;
        public string DescriptorFingerprint { get; }
        public string Layout => ExperimentalPassiveWitness.Layout;
        public TimeSpan TraversalElapsed { get; }
        public bool MatchesEmbeddedIdentity(string identity) => _lease.MatchesEmbeddedIdentity(identity);
        internal bool IsHeldFor(string protectedIdentity) =>
            System.Threading.Volatile.Read(ref _disposed) == 0 && _lease.IsBoundToIdentity(protectedIdentity);

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                _lease.Dispose();
        }
    }
}
