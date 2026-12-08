using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("Spherewright.Bridge.Core.Tests")]
[assembly: InternalsVisibleTo("Spherewright.Plugin")]

namespace Spherewright.Bridge.Core.Safety;

/// <summary>
/// Background Windows verifier for caller-configured slots. Use one worker for the entire budget.
/// The caller selects the slot and supplies previously trusted recovery evidence.
/// </summary>
public sealed class LargeSaveVerificationWorker
{
    public const long MaximumFileBytes = 1L << 30;
    public const long MaximumHeldBytes = MaximumFileBytes + MaximumFileBytes / 2;
    public const int MaximumOutstanding = 2;
    internal const int HashBufferBytes = 1 << 20;
    public static readonly TimeSpan MaximumAge = TimeSpan.FromSeconds(30);

    private readonly object _gate = new object();
    private readonly Func<string, string?> _resolvePath;
    private readonly Action? _afterFirstChunk;
    private bool _running;
    private int _outstanding;
    private long _heldBytes;

    public LargeSaveVerificationWorker(string protectedRoot, params string[] fixedSlots)
        : this(protectedRoot, fixedSlots, afterFirstChunk: null) { }

    // One synchronization point lets tests hold a real, reserved file after hashing its first chunk.
    internal LargeSaveVerificationWorker(string protectedRoot, string[] fixedSlots, Action? afterFirstChunk)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("Large-save verification requires Windows sharing semantics.");
        if (fixedSlots is null || fixedSlots.Length == 0)
            throw new ArgumentException("At least one fixed slot is required.", nameof(fixedSlots));
        var paths = fixedSlots.ToDictionary(slot => slot, slot => WindowsSaveSlot.RequireFixedPath(protectedRoot, slot),
            StringComparer.OrdinalIgnoreCase);
        _resolvePath = slot => paths.TryGetValue(slot, out var path) ? path : null;
        _afterFirstChunk = afterFirstChunk;
    }

    /// <summary>Allows only the supplied prefix followed by an exact N-format GUID and .dsv.</summary>
    public static LargeSaveVerificationWorker ForGeneratedSlots(string protectedRoot, string prefix) =>
        new LargeSaveVerificationWorker(protectedRoot, prefix, afterFirstChunk: null);

    internal LargeSaveVerificationWorker(string protectedRoot, string prefix, Action? afterFirstChunk,
        bool includeManagedCopies = false)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("Large-save verification requires Windows sharing semantics.");
        if (string.IsNullOrEmpty(prefix)) throw new ArgumentException("A generated slot prefix is required.", nameof(prefix));
        const string extension = ".dsv";
        WindowsSaveSlot.RequireFixedPath(protectedRoot, prefix + Guid.Empty.ToString("N") + extension);
        _resolvePath = slot =>
        {
            if (includeManagedCopies && IsManagedCopySlot(slot))
                return WindowsSaveSlot.RequireFixedPath(protectedRoot, slot);
            if (slot.Length != prefix.Length + 32 + extension.Length
                || !slot.StartsWith(prefix, StringComparison.Ordinal)
                || !slot.EndsWith(extension, StringComparison.Ordinal)
                || !Guid.TryParseExact(slot.Substring(prefix.Length, 32), "N", out _))
                return null;
            return WindowsSaveSlot.RequireFixedPath(protectedRoot, slot);
        };
        _afterFirstChunk = afterFirstChunk;
    }

    private static bool IsManagedCopySlot(string slot) => slot.EndsWith(".dsv", StringComparison.Ordinal)
        && SpherewrightSaveNameFactory.IsImportedWorldName(slot.Substring(0, slot.Length - 4));

    public static bool IsCanonicalRecoveryFingerprint(string? value) =>
        value is not null && value.Length == 71 && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.Skip(7).All(character => "0123456789abcdef".Contains(character));

    /// <summary>
    /// Starts one background verification of the known upstream recovery fingerprint.
    /// Returns null when busy. No requests wait in a worker queue.
    /// </summary>
    public Request? TryStart(string fixedSlot, string protectedIdentity, long expectedTick,
        string expectedFingerprint, CancellationToken cancellation, TimeSpan maximumAge)
    {
        if (!IsCanonicalRecoveryFingerprint(expectedFingerprint))
            throw new ArgumentException("A canonical upstream recovery fingerprint is required.", nameof(expectedFingerprint));
        var path = ResolveSlot(fixedSlot);
        ValidateIdentityAndTick(protectedIdentity, expectedTick);
        ValidateDeadline(cancellation, maximumAge);
        return TryReserve()
            ? StartReserved(path, protectedIdentity, expectedTick, expectedFingerprint, null, null, null, cancellation, maximumAge)
            : null;
    }

    // Reserve the same execution and outstanding slots used by known-fingerprint
    // verification before the dispatcher records intent or enters the native writer.
    internal SaveCreationAdmission? TryReserveCheckpoint(string destination, string identity, long tick)
    {
        var slot = Path.GetFileName(destination);
        var path = ResolveSlot(slot);
        if (IsManagedCopySlot(slot) || !string.Equals(path, destination, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The selected checkpoint destination is outside the configured slot.", nameof(destination));
        ValidateIdentityAndTick(identity, tick);
        return TryReserve() ? new SaveCreationAdmission(this, path, identity, tick) : null;
    }

    internal SaveCreationAdmission? TryReserveManagedCopy(string destination, string identity, long tick, string actionId)
    {
        var slot = Path.GetFileName(destination);
        if (!SpherewrightSaveNameFactory.IsImportedWorldName(identity) || slot != identity + ".dsv"
            || !Guid.TryParseExact(actionId, "D", out _))
            throw new ArgumentException("The exact generated import slot and original action are required.", nameof(destination));
        var path = ResolveSlot(slot);
        if (path != destination)
            throw new ArgumentException("The exact import destination is outside the configured root.", nameof(destination));
        ValidateIdentityAndTick(identity, tick);
        // The size is unknown before creation. Reserve its maximum up front,
        // then reduce the charge to the length of the actual held writer file.
        if (!TryReserve(MaximumFileBytes)) return null;
        var ancestors = new WindowsSaveSlot();
        try
        {
            ancestors.HoldAncestors(path, () => { });
            return new SaveCreationAdmission(this, path, identity, tick, actionId, ancestors);
        }
        catch
        {
            ancestors.Dispose();
            ReleaseUnusedAdmission(MaximumFileBytes);
            throw;
        }
    }

    private string ResolveSlot(string fixedSlot) => _resolvePath(fixedSlot)
        ?? throw new ArgumentException("The selected slot is not configured.", nameof(fixedSlot));

    private static void ValidateIdentityAndTick(string protectedIdentity, long expectedTick)
    {
        if (string.IsNullOrWhiteSpace(protectedIdentity) || protectedIdentity.Length > OwnedSavePrefixReader.MaximumIdentityBytes
            || Encoding.UTF8.GetByteCount(protectedIdentity) > OwnedSavePrefixReader.MaximumIdentityBytes)
            throw new ArgumentException("An exact protected identity is required.", nameof(protectedIdentity));
        if (expectedTick < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedTick));
    }

    private static void ValidateDeadline(CancellationToken cancellation, TimeSpan maximumAge)
    {
        if (maximumAge < TimeSpan.FromMilliseconds(1) || maximumAge > MaximumAge)
            throw new ArgumentOutOfRangeException(nameof(maximumAge));
        cancellation.ThrowIfCancellationRequested();
    }

    private bool TryReserve(long heldBytes = 0)
    {
        lock (_gate)
        {
            if (_running || _outstanding >= MaximumOutstanding || heldBytes > MaximumHeldBytes - _heldBytes) return false;
            _running = true;
            _outstanding++;
            _heldBytes += heldBytes;
            return true;
        }
    }

    private void ReleaseUnusedAdmission(long heldBytes = 0)
    {
        lock (_gate)
        {
            _running = false;
            _outstanding--;
            _heldBytes -= heldBytes;
        }
    }

    internal sealed class SaveCreationAdmission : IDisposable
    {
        private LargeSaveVerificationWorker? _worker;
        private readonly string _path;
        private readonly string _identity;
        private readonly long _tick;
        private readonly string? _importAction;
        private readonly WindowsSaveSlot? _importAncestors;

        internal SaveCreationAdmission(LargeSaveVerificationWorker worker, string path, string identity, long tick,
            string? importAction = null, WindowsSaveSlot? importAncestors = null)
        {
            _worker = worker;
            _path = path;
            _identity = identity;
            _tick = tick;
            _importAction = importAction;
            _importAncestors = importAncestors;
        }

        // Pin the positive native receipt's exact file on the caller before
        // yielding to background prefix and hash work. Bytes are charged here.
        internal Request Start(CompletedCheckpointSave completedSave, CancellationToken cancellation, TimeSpan maximumAge)
        {
            if (_importAction is not null || !string.Equals(_path, completedSave.Destination, StringComparison.OrdinalIgnoreCase)
                || _identity != completedSave.Identity || _tick != completedSave.Tick)
                throw new ArgumentException("The completed save does not match the reserved checkpoint.", nameof(completedSave));
            ValidateDeadline(cancellation, maximumAge);
            var worker = Interlocked.Exchange(ref _worker, null)
                ?? throw new InvalidOperationException("The checkpoint admission is no longer available.");
            return worker.StartReserved(_path, _identity, _tick, null, completedSave, null, null, cancellation, maximumAge);
        }

        internal Request Start(CompletedManagedCopySave completedSave, CancellationToken cancellation, TimeSpan maximumAge)
        {
            if (_importAction is null || _importAction != completedSave.ActionId || _path != completedSave.Destination
                || _identity != completedSave.Identity || _tick != completedSave.Tick)
                throw new ArgumentException("The writer receipt does not match the reserved import.", nameof(completedSave));
            ValidateDeadline(cancellation, maximumAge);
            var worker = Interlocked.Exchange(ref _worker, null)
                ?? throw new InvalidOperationException("The import admission is no longer available.");
            return worker.StartReserved(_path, _identity, _tick, null, null, completedSave, _importAncestors, cancellation, maximumAge);
        }

        public void Dispose()
        {
            var worker = Interlocked.Exchange(ref _worker, null);
            if (worker is null) return;
            try { _importAncestors?.Dispose(); }
            finally { worker.ReleaseUnusedAdmission(_importAction is null ? 0 : MaximumFileBytes); }
        }
    }

    private Request StartReserved(string path, string protectedIdentity, long expectedTick, string? expectedFingerprint,
        CompletedCheckpointSave? completedSave, CompletedManagedCopySave? import, WindowsSaveSlot? slot,
        CancellationToken cancellation, TimeSpan maximumAge)
    {
        var reservation = import is null ? 0 : MaximumFileBytes;
        Request request;
        try { request = new Request(cancellation, maximumAge); }
        catch
        {
            try { slot?.Dispose(); }
            finally { ReleaseUnusedAdmission(reservation); }
            throw;
        }

        FileStream? file = null;
        var writtenAt = default(DateTimeOffset);
        try
        {
            if (import is not null)
            {
                file = import.TakeFile();
                writtenAt = WindowsSaveSlot.CheckHeldWriterFile(file, path, request.CheckBudget);
                reservation = Reserve(file.Length, reservation);
            }
            else if (completedSave is not null)
            {
                slot = completedSave.TakeProtection();
                file = slot.OpenHeldFile(path, request.CheckBudget, out writtenAt);
                reservation = Reserve(file.Length);
            }

            var version = completedSave?.Version ?? import?.Version;
            request.Completion = Task.Run(() => Verify(path, protectedIdentity, expectedTick, expectedFingerprint,
                version, import, request, slot ?? new WindowsSaveSlot(), file, reservation, writtenAt));
            return request;
        }
        catch
        {
            try { CloseAndRelease(request, slot, file, reservation); }
            finally
            {
                lock (_gate) _running = false;
                request.Dispose();
            }
            throw;
        }
    }

    private void Verify(string path, string protectedIdentity, long expectedTick, string? expectedFingerprint,
        string? firstEvidenceVersion, CompletedManagedCopySave? import, Request request,
        WindowsSaveSlot slot, FileStream? file, long reservation,
        DateTimeOffset writtenAt)
    {
        var transferred = false;
        try
        {
            if (file is null)
            {
                file = slot.OpenRead(path, request.CheckBudget, out writtenAt);
                reservation = Reserve(file.Length);
            }
            request.CheckBudget();

            file.Position = 0;
            var prefix = OwnedSavePrefixReader.Read(file, protectedIdentity);
            var passive = import?.PassiveWitness;
            if (prefix.FileLength != reservation || !prefix.MatchesExpectedIdentity || prefix.GameTick != expectedTick
                || (firstEvidenceVersion is not null && (prefix.Peaceful != (passive is null) || prefix.GameVersion != firstEvidenceVersion))
                || (import is not null && prefix.Sandbox != import.Sandbox))
                throw new InvalidDataException("The held save did not match its required prefix evidence.");

            var contentHash = HashFile(file, reservation, request);
            WindowsSaveSlot.RequireUnchanged(file, writtenAt);
            var lease = new OwnedSaveRecoveryLease(file, prefix, writtenAt, contentHash, protectedIdentity,
                () => CloseAndRelease(request, slot, file: null, reservation), path, passive, request.CheckBudget);
            transferred = true;
            if (expectedFingerprint is not null && !string.Equals(lease.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            {
                lease.Dispose();
                throw new InvalidDataException("The held save did not match the expected recovery fingerprint.");
            }

            request.Publish(lease);
        }
        finally
        {
            try
            {
                if (!transferred) CloseAndRelease(request, slot, file, reservation);
            }
            finally
            {
                lock (_gate) _running = false;
            }
        }
    }

    private string HashFile(FileStream file, long length, Request request)
    {
        file.Position = 0;
        var buffer = new byte[HashBufferBytes];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        while (true)
        {
            request.CheckBudget();
            var count = file.Read(buffer, 0, buffer.Length);
            request.CheckBudget();
            if (count == 0) break;

            total += count;
            if (total > length)
                throw new InvalidDataException("The save grew past its reserved byte budget.");
            hash.AppendData(buffer, 0, count);
            request.ReportHashed(total);
            if (total == count) _afterFirstChunk?.Invoke();
        }

        if (total != length || file.Length != length)
            throw new InvalidDataException("The reserved save length changed during verification.");
        return BitConverter.ToString(hash.GetHashAndReset()).Replace("-", string.Empty);
    }

    private long Reserve(long length, long alreadyReserved = 0)
    {
        if (length <= 0 || length > MaximumFileBytes)
            throw new InvalidDataException("The save exceeds the per-file byte limit.");
        lock (_gate)
        {
            if (length > MaximumHeldBytes - _heldBytes + alreadyReserved)
                throw new InvalidDataException("The save exceeds the aggregate held-byte budget.");
            _heldBytes += length - alreadyReserved;
            return length;
        }
    }

    private void CloseAndRelease(Request request, WindowsSaveSlot? slot, IDisposable? file, long reserved)
    {
        try
        {
            using (slot) file?.Dispose();
        }
        finally
        {
            lock (_gate)
            {
                _heldBytes -= reserved;
                _outstanding--;
                request.SignalReleased();
            }
        }
    }

    /// <summary>Owns an in-progress verification or an untaken result. Dispose when finished.</summary>
    public sealed class Request : IDisposable
    {
        private readonly object _gate = new object();
        private readonly TaskCompletionSource<bool> _released = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch _age = Stopwatch.StartNew();
        private readonly TimeSpan _maximumAge;
        private readonly CancellationToken _token;
        private readonly CancellationTokenRegistration _discardOnCancellation;
        private readonly Timer _expire;
        private OwnedSaveRecoveryLease? _pending;
        private bool _disposed;
        private bool _deadlineReached;
        private long _bytesHashed;

        internal Request(CancellationToken cancellation, TimeSpan maximumAge)
        {
            _maximumAge = maximumAge;
            _token = cancellation;
            _discardOnCancellation = _token.Register(Discard);
            _expire = new Timer(_ =>
            {
                Volatile.Write(ref _deadlineReached, true);
                Discard();
            }, null, TimeSpan.FromMilliseconds(Math.Ceiling(maximumAge.TotalMilliseconds)), Timeout.InfiniteTimeSpan);
        }

        /// <summary>Finishes when background verification and publication or failure cleanup finish.</summary>
        public Task Completion { get; internal set; } = Task.CompletedTask;

        /// <summary>Finishes when handles are closed and this slot and its bytes are released, even after transfer.</summary>
        public Task Released => _released.Task;
        public long BytesHashed => Interlocked.Read(ref _bytesHashed);

        private bool Expired => Volatile.Read(ref _disposed) || Volatile.Read(ref _deadlineReached)
            || _token.IsCancellationRequested || _age.Elapsed >= _maximumAge;

        internal void CheckBudget()
        {
            if (Expired) throw new OperationCanceledException("Save verification was cancelled or expired.", _token);
        }

        internal void ReportHashed(long count) => Interlocked.Exchange(ref _bytesHashed, count);
        internal void SignalReleased() => _released.SetResult(true);

        internal void Publish(OwnedSaveRecoveryLease candidate)
        {
            lock (_gate)
            {
                if (!Expired)
                {
                    _pending = candidate;
                    return;
                }
            }

            candidate.Dispose();
            throw new OperationCanceledException("The save verification result arrived too late.", _token);
        }

        /// <summary>
        /// Transfers ownership once after the caller's synchronous acceptance check and a final age
        /// and cancellation check. Cancellation after transfer leaves disposal to the recipient.
        /// </summary>
        public OwnedSaveRecoveryLease? Take(Func<OwnedSavePrefixEvidence, bool> accept)
        {
            if (accept is null) throw new ArgumentNullException(nameof(accept));
            if (Completion.Status != TaskStatus.RanToCompletion) return null;

            OwnedSaveRecoveryLease? candidate;
            lock (_gate)
            {
                candidate = _pending;
                _pending = null;
            }
            if (candidate is null) return null;

            try
            {
                if (Expired || !accept(candidate.Prefix)) return null;

                lock (_gate)
                {
                    if (Expired) return null;
                    var accepted = candidate;
                    candidate = null;
                    return accepted;
                }
            }
            finally
            {
                candidate?.Dispose();
            }
        }

        private void Discard()
        {
            OwnedSaveRecoveryLease? pending;
            lock (_gate)
            {
                pending = _pending;
                _pending = null;
            }
            pending?.Dispose();
        }

        /// <summary>
        /// Stops acceptance. Cleanup already owned by the worker, a callback or a consumer can still be in progress.
        /// Observe Released for completion.
        /// </summary>
        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                Volatile.Write(ref _disposed, true);
            }

            try
            {
                Discard();
            }
            finally
            {
                // A concurrent cancellation callback can be waiting for the request lock.
                // Disposing its registration here can wait without holding that lock.
                _expire.Dispose();
                _discardOnCancellation.Dispose();
            }
        }
    }
}
