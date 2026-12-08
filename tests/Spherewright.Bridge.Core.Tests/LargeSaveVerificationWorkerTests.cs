using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Spherewright.Bridge.Core.Safety;
using Xunit;
using Xunit.Abstractions;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class LargeSaveVerificationWorkerTests : IDisposable
{
    private const string Slot = "Candidate.dsv";
    private const string OtherSlot = "Other.dsv";
    private const string Identity = "synthetic-protected-world-identity";
    private const long Tick = 12345;
    private static readonly string UnknownFingerprint = "sha256:" + new string('0', 64);
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"spherewright-verifier-{Guid.NewGuid():N}");
    private readonly ITestOutputHelper _output;

    private string Root => Path.Combine(_parent, "slot");
    private string Save => Path.Combine(Root, Slot);

    public LargeSaveVerificationWorkerTests(ITestOutputHelper output) => _output = output;

    [WindowsFact]
    public async Task TransfersExactUpstreamEvidenceAndProtectsFileAndAncestorsUntilDisposal()
    {
        var expected = WriteFixture();
        using (var baseline = OwnedSaveRecoveryLease.Open(Save, Identity))
        {
            Assert.Equal(expected.Recovery, baseline.Fingerprint);
            Assert.Equal(expected.Content, baseline.ContentFingerprint);
        }

        using var request = Start(CreateWorker(), expected);
        await request.Completion.WaitAsync(TestTimeout);
        using var candidate = Take(request);
        request.Dispose();

        Assert.Equal(expected.Recovery, candidate.Fingerprint);
        Assert.Equal(expected.Content, candidate.ContentFingerprint);
        Assert.True(candidate.Prefix.MatchesExpectedIdentity);
        Assert.True(candidate.IsBoundToIdentity(Identity));
        Assert.False(candidate.IsBoundToIdentity(Identity.ToUpperInvariant()));
        Assert.Equal(Tick, candidate.Prefix.GameTick);
        Assert.True(candidate.Prefix.Peaceful);
        Assert.Null(request.Take(_ => true));
        Assert.False(request.Released.IsCompleted);

        using (var independent = File.OpenRead(Save))
            Assert.Equal(candidate.Prefix.FileLength, independent.Length);

        var replacement = Path.Combine(Root, "replacement.dsv");
        var movedRoot = Root + "-moved";
        File.WriteAllText(replacement, "synthetic replacement");
        Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());
        Assert.Throws<IOException>(() => File.Delete(Save));
        Assert.Throws<IOException>(() => File.Move(Save, Save + ".old"));
        Assert.Throws<IOException>(() => File.Move(replacement, Save, overwrite: true));
        Assert.Throws<IOException>(() => Directory.Move(Root, movedRoot));
        Assert.Throws<IOException>(() => Directory.Move(_parent, _parent + "-moved"));

        candidate.Dispose();
        await request.Released.WaitAsync(TestTimeout);
        using (File.Open(Save, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        File.Move(replacement, Save, overwrite: true);
        File.Delete(Save);
        Directory.Move(Root, movedRoot);
    }

    [WindowsFact]
    public async Task RejectsMissingOrMismatchedFingerprintAndIdentityAndTick()
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        Assert.Throws<ArgumentException>(() => worker.TryStart(Slot, Identity, Tick, "",
            CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));

        await Reject(Identity.ToUpperInvariant(), Tick, expected.Recovery, hashed: false);
        await Reject(Identity, Tick + 1, expected.Recovery, hashed: false);
        await Reject(Identity, Tick, expected.Content, hashed: true);
        var writeTime = File.GetLastWriteTimeUtc(Save);
        using (var file = File.OpenWrite(Save))
        {
            file.Position = file.Length - 1;
            file.WriteByte(0x5a);
        }
        File.SetLastWriteTimeUtc(Save, writeTime);
        await Reject(Identity, Tick, expected.Recovery, hashed: true);

        async Task Reject(string identity, long tick, string fingerprint, bool hashed)
        {
            using var request = Assert.IsType<LargeSaveVerificationWorker.Request>(worker.TryStart(
                Slot, identity, tick, fingerprint, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));
            await Assert.ThrowsAsync<InvalidDataException>(() => request.Completion.WaitAsync(TestTimeout));
            await request.Released.WaitAsync(TestTimeout);
            Assert.Equal(hashed ? new FileInfo(Save).Length : 0L, request.BytesHashed);
            Assert.Null(request.Take(_ => true));
            using var reopened = File.Open(Save, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
    }

    [WindowsFact]
    public async Task HoldsActiveAndReservedCapacityUntilCancellationCleanupFinishes()
    {
        var expected = WriteFixture(length: 2L << 20);
        using var releaseWorker = new ManualResetEventSlim();
        var entered = NewSignal();
        var worker = CreateWorker(() =>
        {
            entered.TrySetResult();
            Assert.True(releaseWorker.Wait(TestTimeout));
        });
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => Start(worker, expected, cancellation: cancelled.Token));

        using var stop = new CancellationTokenSource();
        using var request = Start(worker, expected, cancellation: stop.Token);
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            Assert.Equal(LargeSaveVerificationWorker.HashBufferBytes, request.BytesHashed);
            Assert.False(request.Completion.IsCompleted);
            Assert.Null(TryStart(worker, expected, slot: OtherSlot));
            Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());

            await Race(stop.Cancel, request.Dispose);
            Assert.False(request.Released.IsCompleted);
            Assert.Null(TryStart(worker, expected));
        }
        finally
        {
            releaseWorker.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.Completion.WaitAsync(TestTimeout));
        await request.Released.WaitAsync(TestTimeout);
        Assert.Equal(LargeSaveVerificationWorker.HashBufferBytes, request.BytesHashed);
        Assert.Null(request.Take(_ => true));
        using (File.OpenWrite(Save)) { }
        using var next = Start(worker, expected);
        await next.Completion.WaitAsync(TestTimeout);
        using var candidate = Take(next);
    }

    [WindowsFact]
    public async Task DiscardsPendingCandidatesOnCancellationAndIdleExpiry()
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        using (var stop = new CancellationTokenSource())
        using (var request = Start(worker, expected, cancellation: stop.Token))
        {
            await request.Completion.WaitAsync(TestTimeout);
            Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());
            stop.Cancel();
            await request.Released.WaitAsync(TestTimeout);
            Assert.Null(request.Take(_ => true));
            using var reopened = File.OpenWrite(Save);
        }

        using var idle = Start(worker, expected, age: TimeSpan.FromSeconds(2));
        await idle.Completion.WaitAsync(TestTimeout);
        await idle.Released.WaitAsync(TestTimeout);
        Assert.Null(idle.Take(_ => throw new InvalidOperationException("Expired results must never reach the caller.")));
        using (File.OpenWrite(Save)) { }
    }

    [WindowsFact]
    public async Task RejectsInFlightVerificationAfterTheDeadlineBeforeReadingAnotherChunk()
    {
        var expected = WriteFixture(length: 2L << 20);
        var maximumAge = TimeSpan.FromSeconds(2);
        using var releaseWorker = new ManualResetEventSlim();
        var entered = NewSignal();
        var worker = CreateWorker(() =>
        {
            entered.SetResult();
            Assert.True(releaseWorker.Wait(TestTimeout));
        });

        using var request = Start(worker, expected, age: maximumAge);
        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            await Task.Delay(maximumAge);
            Assert.False(request.Released.IsCompleted);
            Assert.Null(TryStart(worker, expected));
        }
        finally
        {
            releaseWorker.Set();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request.Completion.WaitAsync(TestTimeout));
        await request.Released.WaitAsync(TestTimeout);
        Assert.Equal(LargeSaveVerificationWorker.HashBufferBytes, request.BytesHashed);
        Assert.Null(request.Take(_ => true));
        using (File.OpenWrite(Save)) { }
    }

    [WindowsFact]
    public async Task RejectsAResultThatExpiresDuringAcceptanceAndCountsItUntilCleanup()
    {
        var expected = WriteFixture();
        var other = WriteFixture(slot: OtherSlot);
        var worker = CreateWorker();
        var maximumAge = TimeSpan.FromSeconds(2);
        using var request = Start(worker, expected, age: maximumAge);
        await request.Completion.WaitAsync(TestTimeout);

        using var releaseConsumer = new ManualResetEventSlim();
        var entered = NewSignal();
        var attempt = Task.Run(() => request.Take(_ =>
        {
            entered.SetResult();
            Assert.True(releaseConsumer.Wait(TestTimeout));
            return true;
        }));

        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            using var second = Start(worker, other, slot: OtherSlot);
            await second.Completion.WaitAsync(TestTimeout);

            // The acceptance check stays in progress across a known elapsed deadline,
            // regardless of when the worker or timer thread gets scheduled.
            await Task.Delay(maximumAge);
            Assert.Null(request.Take(_ => throw new InvalidOperationException("Only one consumer can claim the result.")));
            Assert.False(request.Released.IsCompleted);
            Assert.Null(TryStart(worker, expected));
            Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());
        }
        finally
        {
            releaseConsumer.Set();
        }

        using var late = await attempt.WaitAsync(TestTimeout);
        Assert.Null(late);
        await request.Released.WaitAsync(TestTimeout);
        using (File.OpenWrite(Save)) { }
        using var next = Start(worker, expected);
        await next.Completion.WaitAsync(TestTimeout);
    }

    [WindowsFact]
    public async Task CompetingConsumersAndCandidateDisposersTransferAndReleaseExactlyOnce()
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        using var stop = new CancellationTokenSource();
        using var request = Start(worker, expected, cancellation: stop.Token);
        await request.Completion.WaitAsync(TestTimeout);

        var acceptanceCalls = 0;
        OwnedSaveRecoveryLease? TakeOnce() => request.Take(_ =>
        {
            Interlocked.Increment(ref acceptanceCalls);
            return true;
        });
        OwnedSaveRecoveryLease? first = null;
        OwnedSaveRecoveryLease? second = null;
        await Race(() => first = TakeOnce(), () => second = TakeOnce());
        using (first)
        using (second)
        {
            var candidate = Assert.IsType<OwnedSaveRecoveryLease>(first ?? second);
            Assert.True(first is null ^ second is null);
            Assert.Equal(1, acceptanceCalls);

            await Race(stop.Cancel, request.Dispose);
            Assert.False(request.Released.IsCompleted);
            Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());
            await Race(candidate.Dispose, candidate.Dispose);
            await request.Released.WaitAsync(TestTimeout);
        }

        using (File.OpenWrite(Save)) { }
        using var next = Start(worker, expected);
        await next.Completion.WaitAsync(TestTimeout);
        using var pending = Start(worker, expected);
        await pending.Completion.WaitAsync(TestTimeout);
        Assert.Null(TryStart(worker, expected));
        next.Dispose();
        await next.Released.WaitAsync(TestTimeout);
        using var admitted = Start(worker, expected);
        await admitted.Completion.WaitAsync(TestTimeout);
    }

    [WindowsFact]
    public async Task OpenParseWorkerAndConsumerExceptionsAllReleaseCapacityAndHandles()
    {
        var expected = WriteFixture();
        var failWorker = true;
        var worker = CreateWorker(() =>
        {
            if (failWorker) throw new InvalidOperationException("Synthetic worker failure.");
        });

        using (File.Open(Save, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Reject<IOException>();
        await Reject<InvalidOperationException>();
        failWorker = false;

        using (var ready = Start(worker, expected))
        {
            await ready.Completion.WaitAsync(TestTimeout);
            Assert.Throws<InvalidOperationException>(() => ready.Take(_ => throw new InvalidOperationException("Synthetic acceptance failure.")));
            await ready.Released.WaitAsync(TestTimeout);
        }

        using (var ready = Start(worker, expected))
        {
            await ready.Completion.WaitAsync(TestTimeout);
            Assert.Null(ready.Take(_ => false));
            await ready.Released.WaitAsync(TestTimeout);
        }

        File.WriteAllText(Save, "not a save");
        await Reject<InvalidDataException>();
        File.Delete(Save);
        Directory.Move(Root, Root + "-moved");

        async Task Reject<T>() where T : Exception
        {
            using var request = Start(worker, expected);
            await Assert.ThrowsAsync<T>(() => request.Completion.WaitAsync(TestTimeout));
            await request.Released.WaitAsync(TestTimeout);
            Assert.Null(request.Take(_ => true));
        }
    }

    [WindowsFact]
    public async Task RejectsARealAdditionalHardLinkBeforeHashingAndRecoversAfterRemoval()
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        var alias = Path.Combine(Root, "alias.dsv");
        Assert.True(CreateHardLink(alias, Save, IntPtr.Zero), $"CreateHardLinkW failed with {Marshal.GetLastWin32Error()}.");

        using (var linked = Start(worker, expected))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => linked.Completion.WaitAsync(TestTimeout));
            Assert.Equal(0, linked.BytesHashed);
            await linked.Released.WaitAsync(TestTimeout);
        }

        File.Delete(alias);
        using var unlinked = Start(worker, expected);
        await unlinked.Completion.WaitAsync(TestTimeout);
        using var candidate = Take(unlinked);
    }

    [WindowsFact]
    public async Task RejectsNonFixedPathsAndReparsePointsInAncestorsAndAtTheLeaf()
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        foreach (var slot in new[] { @"..\Candidate.dsv", "Candidate.dsv:stream", "NUL.dsv", "COM¹.dsv" })
            Assert.Throws<ArgumentException>(() => new LargeSaveVerificationWorker(Root, slot));
        Assert.Throws<ArgumentException>(() => new LargeSaveVerificationWorker(@"\\host\share", Slot));
        Assert.Throws<ArgumentException>(() => new LargeSaveVerificationWorker(@"C:\\", Slot));
        Assert.Throws<ArgumentException>(() => TryStart(worker, expected, slot: "Unconfigured.dsv"));

        var alternate = Path.Combine(_parent, "alternate");
        Directory.Move(Root, alternate);
        CreateJunction(Root, alternate);
        try
        {
            using var ancestor = Start(worker, expected);
            Assert.Contains("reparse point", (await Assert.ThrowsAsync<InvalidDataException>(
                () => ancestor.Completion.WaitAsync(TestTimeout))).Message);
            await ancestor.Released.WaitAsync(TestTimeout);
        }
        finally { Directory.Delete(Root); }

        Directory.CreateDirectory(Root);
        CreateJunction(Save, alternate);
        try
        {
            using var leaf = Start(worker, expected);
            var failure = await Record.ExceptionAsync(() => leaf.Completion.WaitAsync(TestTimeout));
            Assert.True(failure is InvalidDataException or IOException, failure?.ToString());
            await leaf.Released.WaitAsync(TestTimeout);
        }
        finally { Directory.Delete(Save); }

        try
        {
            File.CreateSymbolicLink(Save, Path.Combine(alternate, Slot));
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 5 or 1314)
        {
            _output.WriteLine("File symlink fixture unavailable with this caller's Windows privileges. Junction checks ran.");
            return;
        }

        try
        {
            using var symlink = Start(worker, expected);
            Assert.Contains("reparse point", (await Assert.ThrowsAsync<InvalidDataException>(
                () => symlink.Completion.WaitAsync(TestTimeout))).Message);
            await symlink.Released.WaitAsync(TestTimeout);
            _output.WriteLine("File symlink rejected.");
        }
        finally { File.Delete(Save); }
    }

    private LargeSaveVerificationWorker CreateWorker(Action? afterFirstChunk = null) =>
        new LargeSaveVerificationWorker(Root, new[] { Slot, OtherSlot }, afterFirstChunk);

    private static LargeSaveVerificationWorker.Request? TryStart(LargeSaveVerificationWorker worker,
        Fingerprints expected, string slot = Slot, CancellationToken cancellation = default, TimeSpan? age = null) =>
        worker.TryStart(slot, Identity, Tick, expected.Recovery, cancellation, age ?? LargeSaveVerificationWorker.MaximumAge);

    private static LargeSaveVerificationWorker.Request Start(LargeSaveVerificationWorker worker,
        Fingerprints expected, string slot = Slot, CancellationToken cancellation = default, TimeSpan? age = null) =>
        Assert.IsType<LargeSaveVerificationWorker.Request>(TryStart(worker, expected, slot, cancellation, age));

    private static OwnedSaveRecoveryLease Take(LargeSaveVerificationWorker.Request request) =>
        Assert.IsType<OwnedSaveRecoveryLease>(request.Take(_ => true));

    private Fingerprints WriteFixture(long length = 4096, string slot = Slot, string identity = Identity)
    {
        Directory.CreateDirectory(Root);
        var path = Path.Combine(Root, slot);
        using var header = OwnedSavePrefixReaderTests.Fixture(identity: identity);
        var bytes = header.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(6), length);
        using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            var block = new byte[(int)Math.Min(length, 1 << 20)];
            new Random(7).NextBytes(block);
            while (file.Position < length)
                file.Write(block, 0, (int)Math.Min(block.Length, length - file.Position));
            file.Flush(flushToDisk: true);
        }

        using var reader = File.OpenRead(path);
        var prefix = OwnedSavePrefixReader.Read(reader, identity);
        reader.Position = 0;
        var sha256 = Convert.ToHexString(SHA256.HashData(reader));
        var writtenAt = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
        return new Fingerprints("sha256:" + sha256.ToLowerInvariant(),
            CanonicalStateHash.Combine("verified-owned-last-exit-v1", prefix.FileLength, prefix.GameTick,
                prefix.SavedAtUtc, prefix.GameVersion, prefix.Peaceful, prefix.Sandbox, prefix.MatchesExpectedIdentity,
                prefix.PrefixEnd, writtenAt, sha256));
    }

    [WindowsFact]
    public async Task ValidatesTheExactUtf8IdentityBoundaryBeforeAdmissionOrFileAccess()
    {
        var boundary = new string('\u00e9', OwnedSavePrefixReader.MaximumIdentityBytes / 2);
        var worker = CreateWorker();
        var entered = 0;
        var observed = CreateWorker(() => Interlocked.Increment(ref entered));
        Assert.Throws<ArgumentException>(() => observed.TryStart(Slot, boundary + "x", Tick,
            UnknownFingerprint, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));
        Assert.False(File.Exists(Save));
        Assert.Equal(0, entered);

        var expected = WriteFixture(identity: boundary);
        using var request = Assert.IsType<LargeSaveVerificationWorker.Request>(worker.TryStart(Slot, boundary, Tick,
            expected.Recovery, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));
        await request.Completion.WaitAsync(TestTimeout);
        using var lease = Take(request);
        Assert.True(lease.IsBoundToIdentity(boundary));
    }

    [WindowsFact]
    public async Task CompetingCancellationAndDisposalReleaseAPendingCandidateOnce()
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        using var stop = new CancellationTokenSource();
        using var request = Start(worker, expected, cancellation: stop.Token);
        await request.Completion.WaitAsync(TestTimeout);
        Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());
        Assert.False(request.Released.IsCompleted);

        await Race(stop.Cancel, request.Dispose);
        await request.Released.WaitAsync(TestTimeout);
        Assert.Null(request.Take(_ => throw new InvalidOperationException("The pending result was discarded.")));
        using (File.Open(Save, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        await AssertCapacityRecovered(worker, expected);
    }

    [WindowsFact]
    public Task CancellationRejectsBlockedAcceptance() => RejectBlockedAcceptance(cancel: true);

    [WindowsFact]
    public Task DisposalRejectsBlockedAcceptance() => RejectBlockedAcceptance(cancel: false);

    private async Task RejectBlockedAcceptance(bool cancel)
    {
        var expected = WriteFixture();
        var worker = CreateWorker();
        using var stop = new CancellationTokenSource();
        using var request = Start(worker, expected, cancellation: stop.Token);
        await request.Completion.WaitAsync(TestTimeout);
        using var returnFromAcceptance = new ManualResetEventSlim();
        var entered = NewSignal();
        var attempt = Task.Run(() => request.Take(_ =>
        {
            entered.SetResult();
            Assert.True(returnFromAcceptance.Wait(TestTimeout));
            return true;
        }));

        try
        {
            await entered.Task.WaitAsync(TestTimeout);
            using var competing = Start(worker, expected);
            await competing.Completion.WaitAsync(TestTimeout);
            if (cancel) stop.Cancel();
            else request.Dispose();
            Assert.False(request.Released.IsCompleted);
            Assert.Null(TryStart(worker, expected));
            Assert.Throws<IOException>(() => File.OpenWrite(Save).Dispose());
            Assert.Null(request.Take(_ => throw new InvalidOperationException("Only the first consumer may inspect.")));
        }
        finally
        {
            returnFromAcceptance.Set();
        }

        Assert.Null(await attempt.WaitAsync(TestTimeout));
        await request.Released.WaitAsync(TestTimeout);
        using (File.Open(Save, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        await AssertCapacityRecovered(worker, expected);
    }

    private static async Task AssertCapacityRecovered(LargeSaveVerificationWorker worker, Fingerprints expected)
    {
        using var first = Start(worker, expected);
        await first.Completion.WaitAsync(TestTimeout);
        using var second = Start(worker, expected);
        await second.Completion.WaitAsync(TestTimeout);
        Assert.Null(TryStart(worker, expected));
    }

    [WindowsFact]
    public async Task GeneratedSlotsRejectOtherNamesAndShareTheSameWorkerBudget()
    {
        const string prefix = "Generated_";
        var firstSlot = prefix + Guid.NewGuid().ToString("N") + ".dsv";
        var secondSlot = prefix + Guid.NewGuid().ToString("N") + ".dsv";
        var firstEvidence = WriteFixture(slot: firstSlot);
        var secondEvidence = WriteFixture(slot: secondSlot);
        var worker = LargeSaveVerificationWorker.ForGeneratedSlots(Root, prefix);
        foreach (var invalid in new[] { firstSlot + ":stream", @"..\" + firstSlot, Slot, prefix + "historical.dsv" })
            Assert.Throws<ArgumentException>(() => TryStart(worker, firstEvidence, slot: invalid));

        using var first = Start(worker, firstEvidence, slot: firstSlot);
        await first.Completion.WaitAsync(TestTimeout);
        using var lease = Take(first);
        using var second = Start(worker, secondEvidence, slot: secondSlot);
        await second.Completion.WaitAsync(TestTimeout);
        Assert.Null(TryStart(worker, firstEvidence, slot: firstSlot));
        lease.Dispose();
        await first.Released.WaitAsync(TestTimeout);
        using var admitted = Start(worker, firstEvidence, slot: firstSlot);
        await admitted.Completion.WaitAsync(TestTimeout);
    }

    private static TaskCompletionSource NewSignal() => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Race(Action first, Action second)
    {
        var start = NewSignal();
        var firstReady = NewSignal();
        var secondReady = NewSignal();
        var left = Run(firstReady, first);
        var right = Run(secondReady, second);
        await Task.WhenAll(firstReady.Task, secondReady.Task).WaitAsync(TestTimeout);
        start.SetResult();
        await Task.WhenAll(left, right).WaitAsync(TestTimeout);

        async Task Run(TaskCompletionSource ready, Action action)
        {
            ready.SetResult();
            await start.Task;
            action();
        }
    }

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
        using var process = Process.Start(command) ?? throw new InvalidOperationException("Failed to start the junction fixture.");
        Assert.True(process.WaitForExit(10_000) && process.ExitCode == 0,
            process.HasExited ? process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd() : "Junction setup timed out.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_parent)) Directory.Delete(_parent, recursive: true);
        if (Directory.Exists(_parent + "-moved")) Directory.Delete(_parent + "-moved", recursive: true);
    }

    private sealed record Fingerprints(string Content, string Recovery);

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Requires Windows sharing semantics."; }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string alias, string existing, IntPtr security);
}
