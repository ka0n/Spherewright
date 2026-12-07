using System.Buffers.Binary;
using System.Security.Cryptography;
using Spherewright.Bridge.Core.Safety;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed class ExperimentalPassiveWitnessTests : IDisposable
{
    private const string Identity = SyntheticPassiveSaveFixture.Identity;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"spherewright-phase0b1-{Guid.NewGuid():N}.bin");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsBothAchievementOrdersAndBindsTheExactHeldBytes(bool reverseAchievements)
    {
        Write(new SyntheticPassiveSaveFixture(reverseAchievements: reverseAchievements));
        string fingerprint;
        using (var baseline = OwnedSaveRecoveryLease.Open(_path, Identity))
            fingerprint = baseline.ContentFingerprint;
        using (var witness = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity))
        {
            Assert.False(witness.Prefix.Peaceful);
            Assert.True(witness.MatchesEmbeddedIdentity(Identity));
            Assert.Equal(fingerprint, witness.ContentFingerprint);
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.OpenWrite(_path).Dispose());
                Assert.Throws<IOException>(() => File.Delete(_path));
                using var independentReader = File.OpenRead(_path);
                Assert.Equal(witness.Prefix.FileLength, independentReader.Length);
            }
        }
        using (File.OpenWrite(_path)) { }
        File.Delete(_path);
        Assert.False(File.Exists(_path));
    }

    [Theory]
    [InlineData(-1f)]
    [InlineData(0.5f)]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(3f)]
    [InlineData(float.Epsilon)]
    [InlineData(-float.Epsilon)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void RejectsEitherValueWhenItIsNotExactlyPassive(float other)
    {
        Write(new SyntheticPassiveSaveFixture(configured: other));
        AssertBadSave();
        Write(new SyntheticPassiveSaveFixture(effective: other));
        AssertBadSave();
    }

    [Fact]
    public void SignedZerosCompareAsNativeNumericZero()
    {
        var negativeZero = BitConverter.Int32BitsToSingle(int.MinValue);
        Write(new SyntheticPassiveSaveFixture(configured: negativeZero, effective: negativeZero));
        using var witness = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity);
        Assert.True(witness.Prefix.MatchesExpectedIdentity);
    }

    [Theory]
    [InlineData("header", 6)]
    [InlineData("build", 29145)]
    [InlineData("data", 12)]
    [InlineData("patch", 22)]
    [InlineData("descriptor", 9)]
    [InlineData("configuredSettings", 1)]
    [InlineData("effectiveSettings", 1)]
    [InlineData("preferences", 22)]
    [InlineData("achievements", 1)]
    [InlineData("history", 19)]
    [InlineData("filter", 0)]
    [InlineData("journalSystem", 1)]
    [InlineData("journalEntry", 1)]
    [InlineData("shieldVersion", 1)]
    [InlineData("achievementCount", -1)]
    [InlineData("fractionatorId", 72)]
    [InlineData("factoryCount", int.MaxValue)]
    [InlineData("factoryCapacity", 1)]
    [InlineData("factoryCapacity", -1)]
    [InlineData("shieldHistory", -1)]
    [InlineData("shieldInnerId", 73)]
    [InlineData("shieldId", 73)]
    [InlineData("shieldId", 117)]
    [InlineData("achievementCount", 3)]
    [InlineData("resourceMultiplier", 0)]
    [InlineData("themeCount", -1)]
    [InlineData("themeCount", int.MaxValue)]
    [InlineData("techCount", int.MaxValue)]
    [InlineData("configuredDensity", 0)]
    [InlineData("effectiveDensity", 0)]
    public void RejectsUnsupportedOrMalformedRecords(string field, int newValue)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets[field]), newValue);
        Write(fixture);
        AssertBadSave();
    }

    [Fact]
    public void RejectsMalformedStringLengthsAndShortMarkers()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        fixture.Bytes[fixture.Offsets["astroString"] + 1] = 0;
        Write(fixture);
        AssertBadSave();

        fixture = new SyntheticPassiveSaveFixture();
        fixture.Bytes[fixture.Offsets["astroString"] + 1] = 128;
        Write(fixture);
        AssertBadSave();

        fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteInt16LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["fractionatorVersion"]), 1);
        Write(fixture);
        AssertBadSave();
    }

    [Theory]
    [InlineData("descriptor")]
    [InlineData("preferences")]
    [InlineData("effectiveSettings")]
    [InlineData("effectiveValue")]
    [InlineData("effectiveDensity")]
    public void RejectsTruncationEvenWithARepairedEnvelope(string field)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        var trim = fixture.Bytes[..(fixture.Offsets[field] + 1)];
        BinaryPrimitives.WriteInt64LittleEndian(trim.AsSpan(6), trim.Length);
        File.WriteAllBytes(_path, trim);
        var error = Record.Exception(() => OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity));
        Assert.True(error is InvalidDataException or EndOfStreamException, error?.ToString());
    }

    [Fact]
    public void RejectsTickFlagAndIdentityConflicts()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        Write(fixture);
        AssertBadSave(identity: "wrong-identity");

        BinaryPrimitives.WriteInt64LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["bodyTick"]), 5);
        Write(fixture);
        AssertBadSave();

        foreach (var field in new[] { "headerSandbox", "headerPeaceful", "descSandbox", "descPeaceful" })
        {
            fixture = new SyntheticPassiveSaveFixture();
            fixture.Bytes[fixture.Offsets[field]] = 1;
            Write(fixture);
            AssertBadSave();
        }

        fixture = new SyntheticPassiveSaveFixture();
        fixture.Bytes[fixture.Offsets["headerPeaceful"]] = 1;
        fixture.Bytes[fixture.Offsets["descPeaceful"]] = 1;
        Write(fixture);
        AssertBadSave();
    }

    [Fact]
    public void PreservesFullFileIntegrityAndRejectsAnUnrelatedTailChange()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        Write(fixture);
        string fingerprint;
        using (var witness = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity))
            fingerprint = witness.ContentFingerprint;
        var modifiedAt = File.GetLastWriteTimeUtc(_path);
        fixture.Bytes[^1] ^= 0x40; // Outside the structural witness, same length and timestamp.
        Write(fixture);
        File.SetLastWriteTimeUtc(_path, modifiedAt);
        using var changed = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity);
        Assert.NotEqual(fingerprint, changed.ContentFingerprint);
        var marker = new object();
        var operation = new ExperimentalPassiveOperation(Identity, fingerprint, Live(marker));
        Assert.False(operation.MatchesCurrent(operation, Live(marker), changed));
    }

    [Theory]
    [InlineData(32_765, true)] // 2 achievement + 32,768 astro + 32,765 journal + 1 tech.
    [InlineData(32_766, false)]
    public void BoundsAggregateRecordVisitsAcrossIndependentSections(int journals, bool valid)
    {
        Write(new SyntheticPassiveSaveFixture(astroRows: 32_768, journals: journals));
        if (valid)
            OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
        else
            Assert.Contains("aggregate record budget", Assert.Throws<InvalidDataException>(() =>
                OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity)).Message);
    }

    [Theory]
    [InlineData(7_000)]
    [InlineData(1_000_000)] // Sample-count multiplication would overflow Int32.
    public void CapsStructuralByteSpanInsideTheExistingFileSizeLimit(int factories)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["factoryCount"] - 4), factories);
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["factoryCount"]), factories);
        BinaryPrimitives.WriteInt64LittleEndian(fixture.Bytes.AsSpan(6), 36L * 1024 * 1024);
        Write(fixture);
        using (var stream = File.OpenWrite(_path)) stream.SetLength(36L * 1024 * 1024);
        var error = Assert.Throws<InvalidDataException>(() => OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity));
        Assert.Contains("structural byte limit", error.Message);
    }

    [Fact]
    public void TraversalDoesNotAllocateCollectionsFromVisitedRecordCounts()
    {
        Write(new SyntheticPassiveSaveFixture(astroRows: 4096, journals: 4096));
        OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
        var start = GC.GetAllocatedBytesForCurrentThread();
        OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.InRange(allocated, 0, 128 * 1024);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void BoundsTheExactStructuralEnd(int overflow)
    {
        const int boundary = 32 * 1024 * 1024;
        var baseline = new SyntheticPassiveSaveFixture(journals: 5, firstAstroName: "");
        var delta = boundary + overflow - baseline.Offsets["effectiveEnd"];
        var fixture = new SyntheticPassiveSaveFixture(journals: 5, firstAstroName: new string('x', delta % 8),
            extraJournalParameters: delta / 8);
        Assert.Equal(boundary + overflow, fixture.Offsets["effectiveEnd"]);
        Write(fixture);
        if (overflow == 0)
            OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
        else
            Assert.Contains("structural byte limit", Assert.Throws<InvalidDataException>(() =>
                OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity)).Message);
    }

    [Theory]
    [InlineData(127, true)]
    [InlineData(128, true)]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void BoundsNativeStringEncoding(int bytes, bool valid)
    {
        // Multibyte characters make this a byte-count test, rather than a character-count test.
        Write(new SyntheticPassiveSaveFixture(firstAstroName: new string('é', bytes / 2) + new string('a', bytes % 2)));
        if (valid)
            OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
        else
            AssertBadSave();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ReadsEmptyAndSinglePayloadSequences(bool fractionator, bool shield)
    {
        Write(new SyntheticPassiveSaveFixture(fractionator: fractionator, shield: shield));
        OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
    }

    [Theory]
    [InlineData("bury", 0)]
    [InlineData("detailFlags", 6)]
    [InlineData("upgradeFilter", 0)]
    [InlineData("techUnlocked", 0)]
    [InlineData("fixedHistory", 20)]
    [InlineData("fixedHistory", 129)]
    public void RejectsNoncanonicalIntermediateFlagsAndReleasesHandle(string field, int offset)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        fixture.Bytes[fixture.Offsets[field] + offset] = 2;
        Write(fixture);
        AssertBadSave();
        using (File.OpenWrite(_path)) { }
        File.Delete(_path);
    }

    [Fact]
    public void RejectsInvalidUtf8AndAOneByteShiftWithUnrelatedZeros()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        fixture.Bytes[fixture.Offsets["astroString"] + 2] = 0xff;
        Write(fixture);
        AssertBadSave();
        fixture = new SyntheticPassiveSaveFixture(effective: 1f);
        var cut = fixture.Offsets["preferences"] + 5;
        byte[] shifted = [.. fixture.Bytes[..cut], 0, .. fixture.Bytes[cut..]];
        BinaryPrimitives.WriteInt64LittleEndian(shifted.AsSpan(6), shifted.Length);
        File.WriteAllBytes(_path, shifted);
        AssertBadSave();
    }

    [Fact]
    public void ReadsVariableJournalParametersAndTechRows()
    {
        Write(new SyntheticPassiveSaveFixture(journals: 3, extraJournalParameters: 7, techRows: 3));
        OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    public void RejectsUninitializedCreationTime(long ticks)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteInt64LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["creationTicks"]), ticks);
        Write(fixture);
        AssertBadSave();
    }

    [Fact]
    public void StructuralEvidenceCanEndWithEffectiveSettings()
    {
        var fixture = new SyntheticPassiveSaveFixture(sandbox: true);
        var end = fixture.Bytes[..fixture.Offsets["effectiveEnd"]];
        BinaryPrimitives.WriteInt64LittleEndian(end.AsSpan(6), end.Length);
        File.WriteAllBytes(_path, end);
        using var witness = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity);
        Assert.True(witness.Prefix.Sandbox);
        Assert.Equal(Hash(end), witness.ContentFingerprint);
    }

    [Theory]
    [InlineData(0f, false)]
    [InlineData(-1f, false)]
    [InlineData(float.NaN, false)]
    [InlineData(float.PositiveInfinity, false)]
    [InlineData(float.Epsilon, true)]
    [InlineData(float.MaxValue, true)]
    public void DensityRequiresFinitePositiveInitialization(float value, bool valid)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteSingleLittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["effectiveDensity"]), value);
        Write(fixture);
        if (valid)
            OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity).Dispose();
        else
            AssertBadSave();
    }

    [Fact]
    public void PairingRequiresFreshModeExactWorldSessionRevisionTickAndOperation()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        Write(fixture);
        using var lease = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity);
        var marker = new object();
        var captured = Live(marker);
        var operation = new ExperimentalPassiveOperation(Identity, Hash(fixture.Bytes), captured);
        Assert.True(operation.MatchesCurrent(operation, Live(marker), lease));
        Assert.False(operation.MatchesCurrent(operation, captured, lease));
        Assert.False(operation.MatchesCurrent(operation, Live(new object()), lease));
        Assert.False(operation.MatchesCurrent(operation, Live(marker, session: "new-session"), lease));
        Assert.False(operation.MatchesCurrent(operation, Live(marker, revision: 8), lease));
        Assert.False(operation.MatchesCurrent(operation, Live(marker, tick: SyntheticPassiveSaveFixture.Tick + 1), lease));
        Assert.False(operation.MatchesCurrent(operation, Live(marker, seed: 1), lease));
        Assert.False(operation.MatchesCurrent(operation, Live(marker, effective: 1f), lease));
        var replacement = new ExperimentalPassiveOperation(Identity, Hash(fixture.Bytes), captured);
        Assert.False(operation.MatchesCurrent(replacement, Live(marker), lease));
        lease.Dispose();
        Assert.False(operation.MatchesCurrent(operation, Live(marker), lease));
    }

    internal static string Hash(byte[] bytes) => "sha256:" + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    internal static ExperimentalPassiveLiveContext Live(object marker, string session = "synthetic-session", long revision = 7,
        long tick = SyntheticPassiveSaveFixture.Tick, int seed = 40203010, float effective = 0f) =>
        ExperimentalPassiveLiveContext.Observe(marker, session, revision, tick, false,
            ExperimentalPassiveWitness.DescriptorFingerprint(638987000000000000L,
                0, 10, 35, 29151, 20200403, seed, 64, 1033, 1, 1f), false, 0f, effective, 1f, 1f)!;

    [Fact]
    public void NativeIdentityAndLiveReadinessRequireEveryPositiveInput()
    {
        var native = ExperimentalPassiveWitness.AssemblyModuleId;
        Assert.True(ExperimentalPassiveWitness.MatchesExecutingAssembly(native, ExperimentalPassiveWitness.AssemblySha256));
        Assert.False(ExperimentalPassiveWitness.MatchesExecutingAssembly(Guid.Empty, ExperimentalPassiveWitness.AssemblySha256));
        Assert.False(ExperimentalPassiveWitness.MatchesExecutingAssembly(native, new string('0', 64)));
        Assert.True(Ready());
        Assert.False(Ready("0.10.35.29145"));
        Assert.False(Ready(thread: false));
        Assert.False(Ready(running: false));
        Assert.False(Ready(loading: true));
        Assert.False(Ready(menu: true));
        Assert.False(Ready(initialized: false));
        Assert.False(Ready(exactData: false));
        Assert.True(ExperimentalPassiveWitness.MatchesLiveBinding("synthetic-session", 7, "synthetic-session", 7));
        Assert.False(ExperimentalPassiveWitness.MatchesLiveBinding("synthetic-session", 8, "synthetic-session", 7));
        Assert.False(ExperimentalPassiveWitness.MatchesLiveBinding("next-session", 7, "synthetic-session", 7));
        Assert.False(ExperimentalPassiveWitness.MatchesLiveBinding(null, 7, "synthetic-session", 7));
        Assert.False(ExperimentalPassiveWitness.IsPassivePair(false, 0f, 0f, 1f, 0f));
        Assert.False(ExperimentalPassiveWitness.IsPassivePair(false, 0f, 1f, 1f, 1f));

        static bool Ready(string version = "0.10.35.29151", bool thread = true, bool running = true,
            bool loading = false, bool menu = false, bool initialized = true, bool exactData = true) =>
            ExperimentalPassiveWitness.IsReadyLiveSample(version, thread, running, loading, menu, initialized, exactData);
    }

    private void Write(SyntheticPassiveSaveFixture fixture) => File.WriteAllBytes(_path, fixture.Bytes);

    private void AssertBadSave(string identity = Identity) =>
        Assert.Throws<InvalidDataException>(() => OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, identity));

    public void Dispose() => File.Delete(_path);
}
