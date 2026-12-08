using Spherewright.Bridge.Core.Safety;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed partial class LargeSaveVerificationWorkerTests
{
    [WindowsFact]
    public async Task FirstEvidencePinsTheSuccessfulSaveAndUsesTheKnownFingerprintBudget()
    {
        const string prefix = "PreFlight_";
        var slot = prefix + Guid.NewGuid().ToString("N") + ".dsv";
        var path = Path.Combine(Root, slot);
        Directory.CreateDirectory(Root);
        var otherSlot = prefix + Guid.NewGuid().ToString("N") + ".dsv";
        var known = WriteFixture(slot: otherSlot);
        using var releaseWorker = new ManualResetEventSlim();
        var entered = NewSignal();
        var worker = new LargeSaveVerificationWorker(Root, prefix, () =>
        {
            entered.TrySetResult();
            Assert.True(releaseWorker.Wait(TestTimeout));
        });
        Fingerprints? expected = null;
        using var completed = CompletedCheckpointSave.Run(path, Identity, "0.10.34.28529", Tick, name =>
        {
            Assert.Equal(Path.GetFileNameWithoutExtension(slot), name);
            Assert.False(File.Exists(path));
            Assert.Throws<IOException>(() => Directory.Move(Root, Root + "-moved"));
            expected = WriteFixture(slot: slot);
            return true;
        }, () => Tick);
        Assert.NotNull(completed);
        using var admission = Assert.IsType<LargeSaveVerificationWorker.SaveCreationAdmission>(
            worker.TryReserveCheckpoint(path, Identity, Tick));
        using var request = admission.Start(completed, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge);
        try
        {
            Assert.Throws<IOException>(() => File.OpenWrite(path).Dispose());
            await entered.Task.WaitAsync(TestTimeout);
            Assert.Null(TryStart(worker, known, slot: otherSlot));
        }
        finally { releaseWorker.Set(); }

        await request.Completion.WaitAsync(TestTimeout);
        using var lease = Take(request);
        Assert.NotNull(expected);
        Assert.Equal(expected.Recovery, lease.Fingerprint);
        Assert.Equal(expected.Content, lease.ContentFingerprint);
        Assert.Equal(Tick, lease.Prefix.GameTick);
        Assert.Throws<IOException>(() => Directory.Move(Root, Root + "-moved"));
        Assert.Throws<InvalidOperationException>(() => admission.Start(
            completed, CancellationToken.None, LargeSaveVerificationWorker.MaximumAge));
        lease.Dispose();
        await request.Released.WaitAsync(TestTimeout);
        using var reopened = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [WindowsFact]
    public void FirstEvidenceRequiresAnUnusedDestinationAndPositiveExactNativeBoundary()
    {
        Directory.CreateDirectory(Root);
        Assert.Null(CompletedCheckpointSave.Run(Save, Identity, "0.10.34.28529", Tick, _ =>
        {
            WriteFixture();
            return false;
        }, () => throw new InvalidOperationException("A refused save must not yield a receipt.")));
        Assert.Throws<IOException>(() => CompletedCheckpointSave.Run(Save, Identity, "0.10.34.28529", Tick,
            _ => throw new InvalidOperationException("An occupied destination must not be written."), () => Tick));
        File.Delete(Save);
        Assert.Throws<InvalidDataException>(() => CompletedCheckpointSave.Run(Save, Identity, "0.10.34.28529", Tick,
            _ => { WriteFixture(); return true; }, () => Tick + 1));
        using var reopened = File.Open(Save, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
}
