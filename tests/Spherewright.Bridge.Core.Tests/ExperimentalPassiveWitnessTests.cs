using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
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
        using var baseline = OwnedSaveRecoveryLease.Open(_path, Identity);
        using var witness = OwnedSaveRecoveryLease.OpenExperimentalPassive(
            _path, Identity, SyntheticPassiveSaveFixture.Tick, baseline.ContentFingerprint);
        Assert.False(witness.Prefix.Peaceful);
        Assert.True(witness.MatchesEmbeddedIdentity(Identity));
        Assert.Equal(baseline.ContentFingerprint, witness.ContentFingerprint);
        if (OperatingSystem.IsWindows())
        {
            using var nativeStyleReader = File.OpenRead(_path);
            Assert.Throws<IOException>(() => File.OpenWrite(_path));
            Assert.Throws<IOException>(() => File.Delete(_path));
        }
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
        Assert.Throws<InvalidDataException>(() =>
            OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity, SyntheticPassiveSaveFixture.Tick + 1));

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
        Assert.Throws<InvalidDataException>(() =>
            OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity, expectedContentFingerprint: fingerprint));
        using var changed = OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity);
        Assert.NotEqual(fingerprint, changed.ContentFingerprint);
    }

    [Fact]
    public void CapsAggregateRecordVisitsAcrossIndependentSections()
    {
        Write(new SyntheticPassiveSaveFixture(astroRows: 33_000, journals: 33_000));
        var error = Assert.Throws<InvalidDataException>(() => OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, Identity));
        Assert.Contains("aggregate record budget", error.Message);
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
        using var stream = new MemoryStream(new SyntheticPassiveSaveFixture(astroRows: 4096, journals: 4096).Bytes);
        var prefix = OwnedSavePrefixReader.Read(stream, Identity);
        var read = GetLayoutReader();
        var arguments = new object[] { stream, prefix, Stopwatch.StartNew() };
        read.Invoke(null, arguments); // Warm up the runtime and reflection path.
        var start = GC.GetAllocatedBytesForCurrentThread();
        read.Invoke(null, arguments);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.InRange(allocated, 0, 64 * 1024);
    }

    [Fact]
    public async Task ParserHonorsTimeAlreadySpentByVerification()
    {
        using var stream = new MemoryStream(new SyntheticPassiveSaveFixture().Bytes);
        var prefix = OwnedSavePrefixReader.Read(stream, Identity);
        var timer = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromMilliseconds(2050));
        var read = GetLayoutReader();
        var error = Assert.Throws<TargetInvocationException>(() => read.Invoke(null, new object[] { stream, prefix, timer }));
        Assert.Contains("two-second work budget", Assert.IsType<InvalidDataException>(error.InnerException).Message);
    }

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

    private static MethodInfo GetLayoutReader() => typeof(OwnedSaveRecoveryLease).Assembly
        .GetType("Spherewright.Bridge.Core.Safety.ExperimentalPassiveSaveLayout", throwOnError: true)!
        .GetMethod("RequirePassive", BindingFlags.Static | BindingFlags.NonPublic)!;

    private void AssertBadSave(string identity = Identity) =>
        Assert.Throws<InvalidDataException>(() => OwnedSaveRecoveryLease.OpenExperimentalPassive(_path, identity));

    public void Dispose() => File.Delete(_path);
}
