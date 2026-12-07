using System.Diagnostics;
using System.Security.Cryptography;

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

    // The Windows slot guard is retained by the worker. The caller still owns stream until this
    // succeeds, then the returned save lease owns it. Both passes run on the supplied file object.
    internal static ExperimentalPassiveSaveLease VerifyExperimentalPassiveFile(FileStream stream, long length,
        DateTimeOffset writtenAt, ExperimentalPassiveOperation operation, Action checkBudget, Action<long> reportHashed)
    {
        checkBudget();
        var prefix = OwnedSavePrefixReader.Read(stream, operation.ProtectedIdentity);
        if (prefix.FileLength != length)
            throw new InvalidDataException("The candidate size changed before verification.");

        var traversal = Stopwatch.StartNew();
        var descriptor = ExperimentalPassiveSaveLayout.RequirePassive(stream, prefix, checkBudget);
        var traversalElapsed = traversal.Elapsed;

        stream.Position = 0;
        var buffer = new byte[ExperimentalPassiveVerificationWorker.HashBufferBytes];
        using var hash = SHA256.Create();
        long total = 0;
        while (true)
        {
            checkBudget();
            var count = stream.Read(buffer, 0, buffer.Length);
            checkBudget();
            if (count == 0) break;
            total += count;
            if (total > length)
                throw new InvalidDataException("The verification file grew past its reserved byte budget.");
            hash.TransformBlock(buffer, 0, count, buffer, 0);
            reportHashed(total);
        }

        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (total != length || stream.Length != length)
            throw new InvalidDataException("The verification file size changed.");
        checkBudget();
        var lease = new OwnedSaveRecoveryLease(stream, prefix, writtenAt,
            BitConverter.ToString(hash.Hash!).Replace("-", string.Empty), operation.ProtectedIdentity);
        var witness = new ExperimentalPassiveSaveLease(lease, descriptor, traversalElapsed);
        if (!operation.MatchesCandidate(witness))
            throw new InvalidDataException("The saved descriptor, tick, Sandbox flag or fingerprint did not match the operation.");
        return witness;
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
