using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Spherewright.Bridge.Core.Safety;
using Xunit;
using Xunit.Abstractions;

namespace Spherewright.Bridge.Core.Tests;

public sealed class ExperimentalPassiveVerificationWorkerTests : IDisposable
{
    private const string SlotName = "Candidate.dsv";
    private const string Identity = SyntheticPassiveSaveFixture.Identity;
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"spherewright-verifier-{Guid.NewGuid():N}");
    private readonly object _world = new();
    private readonly ITestOutputHelper _output;
    private string Root => Path.Combine(_parent, "slot");
    private string PathToSlot => Path.Combine(Root, SlotName);

    public ExperimentalPassiveVerificationWorkerTests(ITestOutputHelper output) => _output = output;

    [WindowsFact]
    public async Task TransfersTheExactLeaseAndProtectsTheFixedPathUntilConsumerDisposal()
    {
        var (worker, operation) = Prepare();
        using var request = Start(worker, operation);
        await request.Completion;
        using var lease = Assert.IsType<ExperimentalPassiveVerificationWorker.VerifiedCandidate>(
            request.Take(operation, Fresh));
        Assert.Equal(operation.ExpectedFingerprint, lease.ContentFingerprint);
        request.Dispose();
        Assert.Null(request.Take(operation, Fresh));

        var replacement = Path.Combine(Root, "replacement.dsv");
        File.WriteAllText(replacement, "synthetic replacement");
        Assert.Throws<IOException>(() => File.OpenWrite(PathToSlot).Dispose());
        Assert.Throws<IOException>(() => File.Delete(PathToSlot));
        Assert.Throws<IOException>(() => File.Move(replacement, PathToSlot, overwrite: true));
        Assert.Throws<IOException>(() => Directory.Move(Root, Root + "-moved"));
        Assert.Throws<IOException>(() => Directory.Move(_parent, _parent + "-moved"));
        using (var independent = File.OpenRead(PathToSlot))
            Assert.Equal(lease.FileLength, independent.Length);

        lease.Dispose();
        using (File.OpenWrite(PathToSlot)) { }
        File.Move(replacement, PathToSlot, overwrite: true);
        File.Delete(PathToSlot);
        Directory.Move(Root, Root + "-moved");
    }

    [WindowsFact]
    public async Task PreCancelledAndDisposedRequestsDoNotPublishOrLeak()
    {
        var (worker, operation) = Prepare();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            worker.TryStart(operation, cancelled.Token, ExperimentalPassiveVerificationWorker.MaximumAge));
        using (File.OpenWrite(PathToSlot)) { }

        using var request = Start(worker, operation);
        request.Dispose();
        try { await request.Completion; }
        catch (OperationCanceledException) { }
        Assert.Null(request.Take(operation, Fresh));
        using (File.OpenWrite(PathToSlot)) { }
        using var next = Start(worker, operation);
        await next.Completion;
        using var lease = Assert.IsType<ExperimentalPassiveVerificationWorker.VerifiedCandidate>(next.Take(operation, Fresh));
    }

    [WindowsFact]
    public async Task CancelsDuringHashingAndRejectsConcurrentAdmissionWithoutQueueing()
    {
        var (worker, operation) = Prepare(256L << 20);
        using var stop = new CancellationTokenSource();
        using var request = Start(worker, operation, stop.Token);
        Assert.True(SpinWait.SpinUntil(() => request.BytesHashed > 0 || request.Completion.IsCompleted, 5000));
        Assert.InRange(request.BytesHashed, 1, (256L << 20) - 1);
        Assert.Null(worker.TryStart(operation, CancellationToken.None, ExperimentalPassiveVerificationWorker.MaximumAge));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.Completion);
        using (File.OpenWrite(PathToSlot)) { }
        Assert.Null(request.Take(operation, Fresh));
        using var repeat = Start(worker, operation);
        await repeat.Completion;
    }

    [WindowsFact]
    public async Task PostVerificationCancellationDiscardsTheHeldFileWithoutTakeOrDispose()
    {
        var (worker, operation) = Prepare();
        using var stop = new CancellationTokenSource();
        using var request = Start(worker, operation, stop.Token);
        await request.Completion;
        Assert.Throws<IOException>(() => File.OpenWrite(PathToSlot).Dispose());
        stop.Cancel();
        using (File.OpenWrite(PathToSlot)) { }
        Assert.Null(request.Take(operation, Fresh));
    }

    [WindowsFact]
    public async Task ExpiresAnUnconsumedResultAndRejectsAnExpiredVerification()
    {
        var (worker, operation) = Prepare();
        using var request = Start(worker, operation, maximumAge: TimeSpan.FromSeconds(2));
        await request.Completion;
        Assert.Throws<IOException>(() => File.OpenWrite(PathToSlot).Dispose());
        Assert.True(SpinWait.SpinUntil(() =>
        {
            try { using (File.OpenWrite(PathToSlot)) { } return true; }
            catch (IOException) { return false; }
        }, 5000));
        Assert.Null(request.Take(operation, Fresh));
        operation = WriteCandidate(64L << 20);
        using var late = Start(worker, operation, maximumAge: TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => late.Completion);
        Assert.Null(late.Take(operation, Fresh));
        using (File.OpenWrite(PathToSlot)) { }
    }

    [WindowsFact]
    public async Task SupersessionAndFreshSessionRevisionWorldTickOrModeDriftRejectAndDispose()
    {
        var (worker, operation) = Prepare();
        var replacement = new ExperimentalPassiveOperation(Identity, operation.ExpectedFingerprint, Fresh());
        await Reject(replacement, () => throw new InvalidOperationException("Superseded requests must not sample."));
        await Reject(operation, () => ExperimentalPassiveWitnessTests.Live(_world, session: "new-session"));
        await Reject(operation, () => ExperimentalPassiveWitnessTests.Live(_world, revision: 8));
        await Reject(operation, () => ExperimentalPassiveWitnessTests.Live(new object()));
        await Reject(operation, () => ExperimentalPassiveWitnessTests.Live(_world, seed: 777));
        await Reject(operation, () => ExperimentalPassiveWitnessTests.Live(_world, tick: SyntheticPassiveSaveFixture.Tick + 1));
        await Reject(operation, () => ExperimentalPassiveWitnessTests.Live(_world, effective: 0.5f));

        using var stop = new CancellationTokenSource();
        using var between = Start(worker, operation, stop.Token);
        await between.Completion;
        Assert.Null(between.Take(operation, () => { stop.Cancel(); return Fresh(); }));
        using (File.OpenWrite(PathToSlot)) { }

        async Task Reject(ExperimentalPassiveOperation current, Func<ExperimentalPassiveLiveContext?> observe)
        {
            using var request = Start(worker, operation);
            await request.Completion;
            Assert.Null(request.Take(current, observe));
            using (File.OpenWrite(PathToSlot)) { }
        }
    }

    [WindowsFact]
    public async Task ReadParserFingerprintAndConsumptionExceptionsReleaseTheSlot()
    {
        var (worker, operation) = Prepare();
        using (File.Open(PathToSlot, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var unavailable = Start(worker, operation))
            await Assert.ThrowsAsync<IOException>(() => unavailable.Completion);

        var wrongHash = new ExperimentalPassiveOperation(Identity, "sha256:" + new string('0', 64), Fresh());
        using (var mismatch = Start(worker, wrongHash))
            await Assert.ThrowsAsync<InvalidDataException>(() => mismatch.Completion);
        var wrongIdentity = new ExperimentalPassiveOperation("synthetic-foreign-world", operation.ExpectedFingerprint, Fresh());
        using (var mismatch = Start(worker, wrongIdentity))
            await Assert.ThrowsAsync<InvalidDataException>(() => mismatch.Completion);

        using (var callback = Start(worker, operation))
        {
            await callback.Completion;
            Assert.Throws<InvalidOperationException>(() =>
                callback.Take(operation, () => throw new InvalidOperationException("synthetic observer failure")));
        }
        operation = WriteCandidate(0, effective: 1f);
        using (var malformed = Start(worker, operation))
            await Assert.ThrowsAsync<InvalidDataException>(() => malformed.Completion);
        File.Delete(PathToSlot);
        Directory.Move(Root, Root + "-moved");
    }

    [WindowsFact]
    public async Task BoundsUnconsumedAndTransferredLeaseCount()
    {
        var (worker, operation) = Prepare();
        using var first = Start(worker, operation);
        await first.Completion;
        using var candidate = Assert.IsType<ExperimentalPassiveVerificationWorker.VerifiedCandidate>(first.Take(operation, Fresh));
        using var second = Start(worker, operation);
        await second.Completion;
        Assert.Null(worker.TryStart(operation, CancellationToken.None, ExperimentalPassiveVerificationWorker.MaximumAge));
        second.Dispose();
        using var later = Start(worker, operation);
        await later.Completion;
    }

    [WindowsFact]
    public async Task RejectsNonFixedPathsAndReparsePointsInTheSlotOrItsAncestors()
    {
        var (worker, operation) = Prepare();
        Assert.Throws<ArgumentException>(() => new ExperimentalPassiveVerificationWorker(Root, @"..\Candidate.dsv"));
        Assert.Throws<ArgumentException>(() => new ExperimentalPassiveVerificationWorker(Root, "Candidate.dsv:stream"));
        Assert.Throws<ArgumentException>(() => new ExperimentalPassiveVerificationWorker(@"\\machine\share", SlotName));

        var alternate = Path.Combine(_parent, "alternate");
        Directory.Move(Root, alternate);
        CreateJunction(Root, alternate);
        try
        {
            using var ancestor = Start(worker, operation);
            Assert.Contains("reparse point", (await Assert.ThrowsAsync<InvalidDataException>(() => ancestor.Completion)).Message);
        }
        finally { Directory.Delete(Root); }

        Directory.CreateDirectory(Root);
        CreateJunction(PathToSlot, alternate);
        try
        {
            using var leaf = Start(worker, operation);
            var failure = await Record.ExceptionAsync(() => leaf.Completion);
            // Some filesystems reject opening a directory through the regular-file flags before querying attributes.
            Assert.True(failure is InvalidDataException or IOException, failure?.ToString());
        }
        finally { Directory.Delete(PathToSlot); }
        Assert.True(File.Exists(Path.Combine(alternate, SlotName)));
    }

    [WindowsFact]
    public async Task RejectsOneBytePastThePerFileLimitBeforeHashing()
    {
        var (worker, operation) = Prepare();
        using (var file = File.OpenWrite(PathToSlot))
            file.SetLength(ExperimentalPassiveVerificationWorker.MaximumFileBytes + 1);
        using var oversized = Start(worker, operation);
        Assert.Contains("per-file byte limit", (await Assert.ThrowsAsync<InvalidDataException>(() => oversized.Completion)).Message);
        Assert.Equal(0, oversized.BytesHashed);
        File.Delete(PathToSlot);
    }

    [MatureSaveTheory]
    [InlineData(174_991_133L)]
    [InlineData(256L << 20)]
    [InlineData(512L << 20)]
    [InlineData(1L << 30)]
    public async Task QualifiesMatureSaveSizesOnTheActualWorker(long bytes)
    {
        var (worker, operation) = Prepare(bytes);
        Assert.Contains("64MiB", Assert.Throws<InvalidDataException>(() =>
            OwnedSaveRecoveryLease.Open(PathToSlot, Identity)).Message);
        using var process = Process.GetCurrentProcess();
        var baselineWorkingSet = process.WorkingSet64;
        var peakWorkingSet = baselineWorkingSet;
        var allocations = GC.GetTotalAllocatedBytes(precise: true);
        var clock = Stopwatch.StartNew();
        var lastHeartbeat = TimeSpan.Zero;
        var largestHeartbeatGap = TimeSpan.Zero;
        var heartbeats = 0;
        using var request = Start(worker, operation);
        // Simulate a waiting dispatcher on this thread. Filesystem work stays on the worker.
        while (!request.Completion.IsCompleted)
        {
            Thread.Sleep(10);
            var now = clock.Elapsed;
            var gap = now - lastHeartbeat;
            if (gap > largestHeartbeatGap) largestHeartbeatGap = gap;
            lastHeartbeat = now;
            heartbeats++;
            process.Refresh();
            peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
        }
        await request.Completion;
        using var lease = Assert.IsType<ExperimentalPassiveVerificationWorker.VerifiedCandidate>(request.Take(operation, Fresh));
        Assert.Equal(bytes, request.BytesHashed);
        Assert.Equal(bytes, lease.FileLength);
        Assert.Equal(operation.ExpectedFingerprint, lease.ContentFingerprint);
        Assert.True(heartbeats >= 2);
        Assert.True(largestHeartbeatGap < TimeSpan.FromSeconds(1));
        _output.WriteLine(FormattableString.Invariant(
            $"WORKER_METRIC,{bytes},{clock.Elapsed.TotalMilliseconds:F1},{baselineWorkingSet},{peakWorkingSet},{GC.GetTotalAllocatedBytes(precise: true) - allocations},{heartbeats},{largestHeartbeatGap.TotalMilliseconds:F1}"));
    }

    [MatureSaveFact]
    public async Task RejectsAggregateLimitWhileTheFirstFullLeaseIsHeld()
    {
        const long bytes = 1L << 30;
        var (worker, operation) = Prepare(bytes);
        using var first = Start(worker, operation);
        await first.Completion;
        using var candidate = Assert.IsType<ExperimentalPassiveVerificationWorker.VerifiedCandidate>(first.Take(operation, Fresh));
        using (var overBudget = Start(worker, operation))
        {
            Assert.Contains("aggregate held-byte budget", (await Assert.ThrowsAsync<InvalidDataException>(
                () => overBudget.Completion)).Message);
            Assert.Equal(0, overBudget.BytesHashed);
        }
        candidate.Dispose();
        using var again = Start(worker, operation);
        await again.Completion;
    }

    private (ExperimentalPassiveVerificationWorker Worker, ExperimentalPassiveOperation Operation) Prepare(long bytes = 0)
    {
        Directory.CreateDirectory(Root);
        return (new ExperimentalPassiveVerificationWorker(Root, SlotName), WriteCandidate(bytes));
    }

    private ExperimentalPassiveLiveContext Fresh() => ExperimentalPassiveWitnessTests.Live(_world);

    private ExperimentalPassiveOperation WriteCandidate(long length, float effective = 0f)
    {
        var bytes = new SyntheticPassiveSaveFixture(effective: effective).Bytes;
        length = Math.Max(bytes.Length, length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(6), length);
        using var file = new FileStream(PathToSlot, FileMode.Create, FileAccess.Write, FileShare.None);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        file.Write(bytes);
        hash.AppendData(bytes);
        if (length > bytes.Length)
        {
            var block = new byte[1 << 20];
            new Random(7).NextBytes(block);
            for (long offset = bytes.Length; offset < length;)
            {
                var count = (int)Math.Min(block.Length, length - offset);
                file.Write(block, 0, count);
                hash.AppendData(block, 0, count);
                offset += count;
            }
        }
        file.Flush(flushToDisk: true);
        var fingerprint = "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        return new ExperimentalPassiveOperation(Identity, fingerprint, Fresh());
    }

    private static ExperimentalPassiveVerificationWorker.Request Start(ExperimentalPassiveVerificationWorker worker,
        ExperimentalPassiveOperation operation, CancellationToken cancellation = default, TimeSpan? maximumAge = null) =>
        Assert.IsType<ExperimentalPassiveVerificationWorker.Request>(
            worker.TryStart(operation, cancellation, maximumAge ?? ExperimentalPassiveVerificationWorker.MaximumAge));

    private static void CreateJunction(string path, string target)
    {
        var command = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        command.ArgumentList.Add("-NoProfile");
        command.ArgumentList.Add("-NonInteractive");
        command.ArgumentList.Add("-Command");
        command.ArgumentList.Add("$ErrorActionPreference='Stop'; New-Item -ItemType Junction -Path $env:SWP_TEST_LINK -Target $env:SWP_TEST_TARGET | Out-Null");
        command.Environment["SWP_TEST_LINK"] = path;
        command.Environment["SWP_TEST_TARGET"] = target;
        using var process = Process.Start(command) ?? throw new Win32Exception("Failed to start the junction fixture.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(5000) && process.ExitCode == 0, stdout + stderr);
    }

    public void Dispose()
    {
        if (Directory.Exists(_parent)) Directory.Delete(_parent, recursive: true);
        if (Directory.Exists(_parent + "-moved")) Directory.Delete(_parent + "-moved", recursive: true);
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Requires Windows file sharing."; }
    }

    private sealed class MatureSaveFactAttribute : FactAttribute
    {
        public MatureSaveFactAttribute() => Skip = MatureSaveSkip;
    }

    private sealed class MatureSaveTheoryAttribute : TheoryAttribute
    {
        public MatureSaveTheoryAttribute() => Skip = MatureSaveSkip;
    }

    private static string? MatureSaveSkip => OperatingSystem.IsWindows()
        && Environment.GetEnvironmentVariable("SPHEREWRIGHT_PASSIVE_QUALIFY") == "1"
            ? null : "Opt in on Windows with SPHEREWRIGHT_PASSIVE_QUALIFY=1 to generate GiB-scale synthetic files.";
}
