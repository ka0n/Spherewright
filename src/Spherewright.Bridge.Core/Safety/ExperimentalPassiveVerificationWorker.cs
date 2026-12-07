using System.Diagnostics;

namespace Spherewright.Bridge.Core.Safety;

/// <summary>
/// Single Windows-only experimental verifier for one configured slot under a protected root.
/// Use one instance for the offline consumer. Filesystem work runs off the caller's dispatcher.
/// </summary>
public sealed class ExperimentalPassiveVerificationWorker
{
    public const long MaximumFileBytes = 1L << 30;
    public const long MaximumHeldBytes = MaximumFileBytes + MaximumFileBytes / 2;
    public const int MaximumOutstanding = 2;
    internal const int HashBufferBytes = 1 << 20;
    public static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(30);

    private readonly object _gate = new object();
    private readonly string _fixedPath;
    private bool _running;
    private int _outstanding;
    private long _heldBytes;

    public ExperimentalPassiveVerificationWorker(string protectedRoot, string fixedSlot)
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows))
            throw new PlatformNotSupportedException("The experimental verifier requires Windows sharing semantics.");
        _fixedPath = ExperimentalPassiveWindowsSlot.RequireFixedPath(protectedRoot, fixedSlot);
    }

    /// <summary>Returns null when busy. No requests wait in a worker queue.</summary>
    public Request? TryStart(ExperimentalPassiveOperation operation, CancellationToken cancellation,
        TimeSpan maximumAge)
    {
        if (operation is null) throw new ArgumentNullException(nameof(operation));
        if (maximumAge < TimeSpan.FromMilliseconds(1) || maximumAge > MaximumAge)
            throw new ArgumentOutOfRangeException(nameof(maximumAge));
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_running || _outstanding >= MaximumOutstanding) return null;
            var request = new Request(operation, cancellation, maximumAge);
            _running = true;
            _outstanding++;
            request.Completion = Task.Run(() => Verify(request));
            return request;
        }
    }

    private void Verify(Request request)
    {
        var slot = new ExperimentalPassiveWindowsSlot();
        FileStream? file = null;
        OwnedSaveRecoveryLease.ExperimentalPassiveSaveLease? save = null;
        long reservation = 0;
        var moved = false;
        try
        {
            file = slot.OpenRead(_fixedPath, request.CheckBudget, out var writtenAt);
            reservation = Reserve(file.Length);
            save = OwnedSaveRecoveryLease.VerifyExperimentalPassiveFile(file, reservation, writtenAt, request.Operation,
                request.CheckBudget, request.ReportHashed);
            file = null; // The save lease now owns the file.
            request.CheckBudget();
            var verified = new VerifiedCandidate(this, slot, save, reservation);
            moved = true;
            request.Publish(verified);
        }
        finally
        {
            try
            {
                if (!moved)
                {
                    try { save?.Dispose(); file?.Dispose(); }
                    finally
                    {
                        slot.Dispose();
                        Release(reservation);
                    }
                }
            }
            finally { lock (_gate) _running = false; }
        }
    }

    private long Reserve(long length)
    {
        if (length <= 0 || length > MaximumFileBytes)
            throw new InvalidDataException("The candidate exceeds the experimental per-file byte limit.");
        lock (_gate)
        {
            if (length > MaximumHeldBytes - _heldBytes)
                throw new InvalidDataException("The candidate exceeds the experimental aggregate held-byte budget.");
            _heldBytes += length;
            return length;
        }
    }

    private void Release(long reserved)
    {
        lock (_gate)
        {
            _heldBytes -= reserved;
            _outstanding--;
        }
    }

    public sealed class Request : IDisposable
    {
        private readonly object _gate = new object();
        private readonly Stopwatch _age = Stopwatch.StartNew();
        private readonly TimeSpan _maximumAge;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _discardOnCancellation;
        private readonly Timer _expire;
        private VerifiedCandidate? _pending;
        private bool _disposed;
        private bool _deadlineReached;
        private long _bytesHashed;

        internal Request(ExperimentalPassiveOperation operation, CancellationToken cancellation, TimeSpan maximumAge)
        {
            Operation = operation;
            _maximumAge = maximumAge;
            _token = cancellation;
            _discardOnCancellation = _token.Register(Discard);
            _expire = new Timer(_ =>
            {
                Volatile.Write(ref _deadlineReached, true);
                Discard();
            }, null, TimeSpan.FromMilliseconds(Math.Ceiling(maximumAge.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
        }

        internal ExperimentalPassiveOperation Operation { get; }
        public Task Completion { get; internal set; } = Task.CompletedTask;
        public long BytesHashed => Interlocked.Read(ref _bytesHashed);
        private bool Expired => Volatile.Read(ref _disposed) || Volatile.Read(ref _deadlineReached)
            || _token.IsCancellationRequested || _age.Elapsed >= _maximumAge;

        internal void CheckBudget()
        {
            if (Expired)
                throw new OperationCanceledException("Experimental verification was cancelled or expired.", _token);
        }

        internal void ReportHashed(long count) => Interlocked.Exchange(ref _bytesHashed, count);

        internal void Publish(VerifiedCandidate candidate)
        {
            lock (_gate)
            {
                if (!_disposed && !Expired)
                {
                    _pending = candidate;
                    return;
                }
            }
            candidate.Dispose();
            throw new OperationCanceledException("The experimental verification result has expired.", _token);
        }

        /// <summary>
        /// Once completion succeeds, consume exactly once and hold the returned lease until finished.
        /// The callback must synchronously sample the current live mode on the trusted dispatcher.
        /// The current operation and cancellation must still be checked before any future native dispatch.
        /// </summary>
        public VerifiedCandidate? Take(ExperimentalPassiveOperation current,
            Func<ExperimentalPassiveLiveContext?> observeCurrent)
        {
            if (observeCurrent is null) throw new ArgumentNullException(nameof(observeCurrent));
            if (Completion.Status != TaskStatus.RanToCompletion) return null;

            VerifiedCandidate? candidate;
            lock (_gate)
            {
                candidate = _pending;
                _pending = null;
            }
            if (candidate is null) return null;
            try
            {
                if (!ReferenceEquals(Operation, current) || Expired
                    || !Operation.MatchesCurrent(current, observeCurrent(), candidate.Lease))
                    return null;
                lock (_gate)
                {
                    if (_disposed || Expired) return null;
                    var verified = candidate;
                    candidate = null;
                    return verified;
                }
            }
            finally { candidate?.Dispose(); }
        }

        private void Discard()
        {
            VerifiedCandidate? pending;
            lock (_gate)
            {
                pending = _pending;
                _pending = null;
            }
            pending?.Dispose();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            Discard();
            _discardOnCancellation.Dispose();
            _expire.Dispose();
        }
    }

    public sealed class VerifiedCandidate : IDisposable
    {
        private ExperimentalPassiveVerificationWorker? _owner;
        private readonly ExperimentalPassiveWindowsSlot _slot;
        private readonly long _reserved;

        internal VerifiedCandidate(ExperimentalPassiveVerificationWorker owner, ExperimentalPassiveWindowsSlot slot,
            OwnedSaveRecoveryLease.ExperimentalPassiveSaveLease lease, long reserved)
        {
            _owner = owner;
            _slot = slot;
            _reserved = reserved;
            Lease = lease;
        }

        internal OwnedSaveRecoveryLease.ExperimentalPassiveSaveLease Lease { get; }
        public string ContentFingerprint => Lease.ContentFingerprint;
        public long FileLength => Lease.Prefix.FileLength;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            try { Lease.Dispose(); }
            finally
            {
                _slot.Dispose();
                owner.Release(_reserved);
            }
        }
    }
}
