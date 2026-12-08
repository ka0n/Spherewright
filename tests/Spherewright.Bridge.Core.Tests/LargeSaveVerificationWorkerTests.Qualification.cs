using System.Diagnostics;
using Spherewright.Bridge.Core.Safety;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class LargeSaveVerificationWorkerTests
{
    [WindowsFact]
    public async Task RejectsOneBytePastThePerFileLimitBeforeHashingAndReleasesCapacity()
    {
        var expected = WriteFixture();
        using (var file = File.OpenWrite(Save))
            file.SetLength(LargeSaveVerificationWorker.MaximumFileBytes + 1);

        var worker = CreateWorker();
        using (var oversized = Start(worker, expected))
        {
            Assert.Contains("per-file byte limit", (await Assert.ThrowsAsync<InvalidDataException>(
                () => oversized.Completion.WaitAsync(TestTimeout))).Message);
            Assert.Equal(0, oversized.BytesHashed);
            await oversized.Released.WaitAsync(TestTimeout);
        }

        expected = WriteFixture();
        using var valid = Start(worker, expected);
        await valid.Completion.WaitAsync(TestTimeout);
        using var candidate = Take(valid);
    }

    [LargeFixtureTheory]
    [InlineData(64L << 20)]
    [InlineData(256L << 20)]
    [InlineData(512L << 20)]
    [InlineData(1L << 30)]
    public async Task VerifiesSyntheticFilesAtRepresentativeSizes(long length)
    {
        var expected = WriteFixture(length);
        var worker = CreateWorker();
        using var process = Process.GetCurrentProcess();
        var baselineWorkingSet = process.WorkingSet64;
        var peakWorkingSet = baselineWorkingSet;
        var allocations = GC.GetTotalAllocatedBytes(precise: true);
        var timer = Stopwatch.StartNew();
        var lastHeartbeat = TimeSpan.Zero;
        var largestHeartbeatGap = TimeSpan.Zero;
        var heartbeats = 0;

        using var request = Start(worker, expected);
        // This is a cache-eligible synthetic heartbeat, independent of Unity or a native load.
        while (!request.Completion.IsCompleted)
        {
            await Task.Delay(10);
            var now = timer.Elapsed;
            var gap = now - lastHeartbeat;
            if (gap > largestHeartbeatGap) largestHeartbeatGap = gap;
            lastHeartbeat = now;
            heartbeats++;
            process.Refresh();
            peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
        }

        await request.Completion;
        timer.Stop();
        using var candidate = Take(request);
        Assert.Equal(length, request.BytesHashed);
        Assert.Equal(length, candidate.Prefix.FileLength);
        Assert.Equal(expected.Content, candidate.ContentFingerprint);
        Assert.Equal(expected.Recovery, candidate.Fingerprint);
        _output.WriteLine(FormattableString.Invariant(
            $"WORKER_METRIC,{length},{timer.Elapsed.TotalMilliseconds:F1},{baselineWorkingSet},{peakWorkingSet},{GC.GetTotalAllocatedBytes(precise: true) - allocations},{heartbeats},{largestHeartbeatGap.TotalMilliseconds:F1}"));
    }

    [LargeFixtureFact]
    public async Task EnforcesExactAggregateBoundaryAndRecoversAfterRejectedReservationsAndRelease()
    {
        var primary = WriteFixture(LargeSaveVerificationWorker.MaximumFileBytes);
        var secondary = WriteFixture(LargeSaveVerificationWorker.MaximumHeldBytes
            - LargeSaveVerificationWorker.MaximumFileBytes, OtherSlot);
        var otherPath = Path.Combine(Root, OtherSlot);
        using (var over = File.OpenWrite(otherPath)) over.SetLength(over.Length + 1);

        var copy = NewManagedCopy();
        var worker = new LargeSaveVerificationWorker(Root, Slot, OtherSlot, Path.GetFileName(copy.Path));
        using var first = Start(worker, primary);
        await first.Completion.WaitAsync(TestTimeout);
        using var firstLease = Take(first);
        Assert.Null(worker.TryReserveManagedCopy(copy.Path, copy.Identity, Tick, copy.Action));
        using (var rejected = Start(worker, secondary, slot: OtherSlot))
        {
            Assert.Contains("aggregate held-byte budget", (await Assert.ThrowsAsync<InvalidDataException>(
                () => rejected.Completion.WaitAsync(TestTimeout))).Message);
            Assert.Equal(0, rejected.BytesHashed);
            await rejected.Released.WaitAsync(TestTimeout);
        }

        // Recreate the same length and protected evidence after the failed reservation.
        secondary = WriteFixture(LargeSaveVerificationWorker.MaximumHeldBytes
            - LargeSaveVerificationWorker.MaximumFileBytes, OtherSlot);
        using var second = Start(worker, secondary, slot: OtherSlot);
        await second.Completion.WaitAsync(TestTimeout);
        using var secondLease = Take(second);
        Assert.Equal(LargeSaveVerificationWorker.MaximumHeldBytes, firstLease.Prefix.FileLength + secondLease.Prefix.FileLength);
        Assert.Null(TryStart(worker, primary));

        firstLease.Dispose();
        await first.Released.WaitAsync(TestTimeout);
        using (var import = worker.TryReserveManagedCopy(copy.Path, copy.Identity, Tick, copy.Action))
            Assert.NotNull(import);
        using var again = Start(worker, primary);
        await again.Completion.WaitAsync(TestTimeout);
        using var againLease = Take(again);
    }

    private sealed class LargeFixtureFactAttribute : FactAttribute
    {
        public LargeFixtureFactAttribute() => Skip = LargeFixtureSkip;
    }

    private sealed class LargeFixtureTheoryAttribute : TheoryAttribute
    {
        public LargeFixtureTheoryAttribute() => Skip = LargeFixtureSkip;
    }

    private static string? LargeFixtureSkip => OperatingSystem.IsWindows()
        && Environment.GetEnvironmentVariable("SPHEREWRIGHT_QUALIFY_LARGE_SAVES") == "1"
            ? null : "Opt in on Windows with SPHEREWRIGHT_QUALIFY_LARGE_SAVES=1 to generate GiB-scale synthetic files.";
}
