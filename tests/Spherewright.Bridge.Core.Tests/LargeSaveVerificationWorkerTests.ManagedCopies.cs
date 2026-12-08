using Spherewright.Bridge.Core.Safety;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class LargeSaveVerificationWorkerTests
{
    [WindowsFact]
    public async Task ManagedPassiveWitnessIsProducedByTheSameStreamPrefixAndOneShotLease()
    {
        Directory.CreateDirectory(Root);
        var worker = new LargeSaveVerificationWorker(Root, "PreFlight_", null, includeManagedCopies: true);
        var firstCopy = NewManagedCopy();
        using var first = StartPassiveCopy(worker, firstCopy, out var firstStream);
        await first.Completion.WaitAsync(TestTimeout);
        using var firstLease = Take(first);
        var firstMode = Assert.IsType<PassiveSaveEvidence>(firstLease.PassiveEvidence);
        Assert.Same(firstLease.Prefix, firstMode.Prefix);
        Assert.True(firstLease.IsBoundToPath(firstCopy.Path));
        Assert.True(firstStream.CanRead);
        Assert.Equal(firstLease.Prefix.FileLength, first.BytesHashed);
        Assert.Null(first.Take(_ => true));

        var secondCopy = NewManagedCopy();
        using var second = StartPassiveCopy(worker, secondCopy, out var secondStream);
        await second.Completion.WaitAsync(TestTimeout);
        using var secondLease = Take(second);
        var secondMode = Assert.IsType<PassiveSaveEvidence>(secondLease.PassiveEvidence);
        Assert.Same(secondLease.Prefix, secondMode.Prefix);
        Assert.NotSame(firstLease.Prefix, secondMode.Prefix);
        Assert.NotSame(firstMode, secondMode);
        Assert.Equal(firstMode.DescriptorFingerprint, secondMode.DescriptorFingerprint);
        Assert.False(firstLease.IsBoundToPath(secondCopy.Path));
        Assert.NotEqual(firstLease.ContentFingerprint, secondLease.ContentFingerprint);
        Assert.True(secondStream.CanRead);
        Assert.Null(worker.TryReserveCheckpoint(NewCheckpointSlot(), Identity, Tick));

        firstLease.Dispose();
        await first.Released.WaitAsync(TestTimeout);
        Assert.False(firstStream.CanRead);
        using var checkpoint = worker.TryReserveCheckpoint(NewCheckpointSlot(), Identity, Tick);
        Assert.NotNull(checkpoint);
        secondLease.Dispose();
        await second.Released.WaitAsync(TestTimeout);
        Assert.False(secondStream.CanRead);
    }

    [WindowsFact]
    public async Task ManagedPassiveCannotBorrowProofFromAnotherBodyOrAnUnselectedMode()
    {
        Directory.CreateDirectory(Root);
        var worker = new LargeSaveVerificationWorker(Root, "PreFlight_", null, includeManagedCopies: true);
        foreach (var fault in new[] { "other-descriptor", "header-body-mode-disagreement", "unsupported-layout", "no-Passive-witness" })
        {
            var copy = NewManagedCopy();
            using var request = StartPassiveCopy(worker, copy, out var stream, fault);
            await Assert.ThrowsAsync<InvalidDataException>(() => request.Completion.WaitAsync(TestTimeout));
            await request.Released.WaitAsync(TestTimeout);
            Assert.Null(request.Take(_ => true));
            Assert.False(stream.CanRead);
        }
    }

    [WindowsFact]
    public void ManagedCopyReceiptBindsTheOriginalActionAndExactFileHandle()
    {
        Directory.CreateDirectory(Root);
        var worker = new LargeSaveVerificationWorker(Root, "PreFlight_", null, includeManagedCopies: true);
        var copy = NewManagedCopy();
        var substitute = NewManagedCopy();
        using var admission = worker.TryReserveManagedCopy(copy.Path, copy.Identity, SyntheticPassiveSaveFixture.Tick, copy.Action);
        Assert.NotNull(admission);
        var bytes = new SyntheticPassiveSaveFixture(identity: copy.Identity).Bytes;
        using (var wrongAction = new CompletedManagedCopySave(substitute.Action, copy.Path, copy.Identity,
            PassiveModeWitness.GameVersion, SyntheticPassiveSaveFixture.Tick, false, OpenExclusiveWriter(copy.Path, bytes)))
        {
            Assert.Throws<ArgumentException>(() => admission.Start(wrongAction, CancellationToken.None,
                LargeSaveVerificationWorker.MaximumAge));
        }
        var stream = OpenExclusiveWriter(substitute.Path, bytes);
        using var wrongFile = new CompletedManagedCopySave(copy.Action, copy.Path, copy.Identity,
            PassiveModeWitness.GameVersion, SyntheticPassiveSaveFixture.Tick, false, stream);
        Assert.Throws<InvalidDataException>(() => admission.Start(wrongFile, CancellationToken.None,
            LargeSaveVerificationWorker.MaximumAge));
        Assert.False(stream.CanRead);
        using var checkpoint = worker.TryReserveCheckpoint(NewCheckpointSlot(), Identity, Tick);
        Assert.NotNull(checkpoint);
        Assert.Throws<ArgumentException>(() => worker.TryReserveCheckpoint(copy.Path, copy.Identity, Tick));
        Assert.Throws<ArgumentException>(() => worker.TryStart(Path.GetFileName(copy.Path), copy.Identity, Tick,
            string.Empty, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));
    }

    private LargeSaveVerificationWorker.Request StartPassiveCopy(LargeSaveVerificationWorker worker,
        (string Path, string Identity, string Action) copy, out FileStream stream, string? fault = null)
    {
        using var admission = worker.TryReserveManagedCopy(copy.Path, copy.Identity, SyntheticPassiveSaveFixture.Tick, copy.Action);
        Assert.NotNull(admission);
        var fixture = new SyntheticPassiveSaveFixture(identity: copy.Identity);
        var descriptor = PassiveModeWitness.DescriptorFingerprint(638987000000000000L,
            0, 10, 35, 29151, 20200403, 40203010, 64, 1033, 1, 1f);
        var witness = PassiveLiveEvidence.Observe(new object(), "synthetic-session", 1,
            SyntheticPassiveSaveFixture.Tick, false, descriptor, false, 0, 0, 1, 1);
        Assert.NotNull(witness);
        if (fault == "other-descriptor")
            BitConverter.GetBytes(2f).CopyTo(fixture.Bytes, fixture.Offsets["resourceMultiplier"]);
        if (fault == "header-body-mode-disagreement") fixture.Bytes[fixture.Offsets["descPeaceful"]] = 1;
        if (fault == "unsupported-layout") fixture.Bytes[fixture.Offsets["patch"]] = 22;
        stream = OpenExclusiveWriter(copy.Path, fixture.Bytes);
        using var receipt = new CompletedManagedCopySave(copy.Action, copy.Path, copy.Identity,
            PassiveModeWitness.GameVersion, SyntheticPassiveSaveFixture.Tick, false, stream,
            fault == "no-Passive-witness" ? null : witness);
        return admission.Start(receipt, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge);
    }

    private (string Path, string Identity, string Action) NewManagedCopy()
    {
        var identity = SpherewrightSaveNameFactory.CreateImportedWorldName(DateTimeOffset.UnixEpoch, Guid.NewGuid());
        return (Path.Combine(Root, identity + ".dsv"), identity, Guid.NewGuid().ToString("D"));
    }

    private string NewCheckpointSlot() => Path.Combine(Root, $"PreFlight_{Guid.NewGuid():N}.dsv");

    private static FileStream OpenExclusiveWriter(string path, byte[] bytes)
    {
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
