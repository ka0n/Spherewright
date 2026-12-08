using System.Buffers.Binary;
using Spherewright.Bridge.Core.Safety;
using Xunit;

namespace Spherewright.Bridge.Core.Tests;

public sealed class PassiveModeWitnessTests
{
    private const string Identity = SyntheticPassiveSaveFixture.Identity;
    private byte[] _bytes = Array.Empty<byte>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsBothAchievementOrdersFromTheSuppliedHeldStream(bool reverseAchievements)
    {
        Write(new SyntheticPassiveSaveFixture(reverseAchievements: reverseAchievements));
        using var stream = new MemoryStream(_bytes, writable: false);
        var prefix = OwnedSavePrefixReader.Read(stream, Identity);
        stream.Position = 7;

        var evidence = PassiveSaveReader.Read(stream, prefix, static () => { });

        Assert.Same(prefix, evidence.Prefix);
        Assert.True(evidence.Prefix.MatchesExpectedIdentity);
        Assert.Equal(SyntheticPassiveSaveFixture.Tick, evidence.Prefix.GameTick);
        Assert.False(evidence.Prefix.Peaceful);
        Assert.False(evidence.Prefix.Sandbox);
        Assert.Equal(PassiveModeWitness.Layout, evidence.Layout);
        Assert.Equal(Live(new object())!.DescriptorFingerprint, evidence.DescriptorFingerprint);
        Assert.Equal(7, stream.Position);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void ChecksTheBorrowedStreamAndReturnsItUnchangedOnCancellation()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        using var stream = new MemoryStream(fixture.Bytes, writable: false);
        var prefix = OwnedSavePrefixReader.Read(stream, Identity);
        var initialPosition = stream.Position;
        Assert.Throws<OperationCanceledException>(() => PassiveSaveReader.Read(stream, prefix, () =>
        {
            if (stream.Position > initialPosition) throw new OperationCanceledException();
        }));
        Assert.Equal(initialPosition, stream.Position);
        Assert.True(stream.CanRead);

        using var shorter = new MemoryStream(fixture.Bytes[..^1], writable: false);
        Assert.Throws<InvalidDataException>(() => PassiveSaveReader.Read(shorter, prefix, static () => { }));
        using var writable = new MemoryStream(fixture.Bytes);
        Assert.Throws<ArgumentException>(() => PassiveSaveReader.Read(writable, prefix, static () => { }));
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
        Assert.False(PassiveModeWitness.IsPassivePair(false, other, 0f, 1f, 1f));
        Assert.False(PassiveModeWitness.IsPassivePair(false, 0f, other, 1f, 1f));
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
        var witness = Read();
        Assert.True(witness.Prefix.MatchesExpectedIdentity);
    }

    [Theory]
    [InlineData("header", 6)]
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
    public void RejectsOlderVersionEvenWhenUpstreamAcceptsItsPrefix()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["build"]), 29145);
        using var stream = new MemoryStream(fixture.Bytes, writable: false);
        var prefix = OwnedSavePrefixReader.Read(stream, Identity);
        Assert.True(prefix.MatchesExpectedIdentity);
        Assert.Equal("0.10.35.29145", prefix.GameVersion);
        Assert.Throws<InvalidDataException>(() => PassiveSaveReader.Read(stream, prefix, static () => { }));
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
        _bytes = trim;
        var error = Record.Exception(() => Read());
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
    public void ReturnsExactHistoricalTickWhenHeaderAndBodyAgree()
    {
        var fixture = new SyntheticPassiveSaveFixture();
        const int headerTickOffset = 6 + sizeof(long) + sizeof(int) + 2 + 4 * sizeof(int);
        var changedTick = SyntheticPassiveSaveFixture.Tick + 1;
        BinaryPrimitives.WriteInt64LittleEndian(fixture.Bytes.AsSpan(headerTickOffset), changedTick);
        BinaryPrimitives.WriteInt64LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["bodyTick"]), changedTick);
        Write(fixture);
        Assert.Equal(changedTick, Read().Prefix.GameTick);
    }

    [Theory]
    [InlineData(32_765, true)] // 2 achievement + 32,768 astro + 32,765 journal + 1 tech.
    [InlineData(32_766, false)]
    public void BoundsAggregateRecordVisitsAcrossIndependentSections(int journals, bool valid)
    {
        Write(new SyntheticPassiveSaveFixture(astroRows: 32_768, journals: journals));
        if (valid)
            Read();
        else
            Assert.Contains("aggregate record budget", Assert.Throws<InvalidDataException>(() =>
                Read()).Message);
    }

    [Theory]
    [InlineData(7_000)]
    [InlineData(1_000_000)] // Sample-count multiplication would overflow Int32.
    public void CapsStructuralByteSpanBeforeSeekingLargeRecords(int factories)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["factoryCount"] - 4), factories);
        BinaryPrimitives.WriteInt32LittleEndian(fixture.Bytes.AsSpan(fixture.Offsets["factoryCount"]), factories);
        BinaryPrimitives.WriteInt64LittleEndian(fixture.Bytes.AsSpan(6), 36L * 1024 * 1024);
        Write(fixture);
        Array.Resize(ref _bytes, 36 * 1024 * 1024);
        var error = Assert.Throws<InvalidDataException>(() => Read());
        Assert.Contains("structural byte limit", error.Message);
    }

    [Fact]
    public void TraversalDoesNotAllocateCollectionsFromVisitedRecordCounts()
    {
        Write(new SyntheticPassiveSaveFixture(astroRows: 4096, journals: 4096));
        Read();
        var start = GC.GetAllocatedBytesForCurrentThread();
        Read();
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
            Read();
        else
            Assert.Contains("structural byte limit", Assert.Throws<InvalidDataException>(() =>
                Read()).Message);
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
            Read();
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
        Read();
    }

    [Theory]
    [InlineData("bury", 0)]
    [InlineData("detailFlags", 6)]
    [InlineData("upgradeFilter", 0)]
    [InlineData("techUnlocked", 0)]
    [InlineData("fixedHistory", 20)]
    [InlineData("fixedHistory", 129)]
    public void RejectsNoncanonicalIntermediateFlags(string field, int offset)
    {
        var fixture = new SyntheticPassiveSaveFixture();
        fixture.Bytes[fixture.Offsets[field] + offset] = 2;
        Write(fixture);
        AssertBadSave();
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
        _bytes = shifted;
        AssertBadSave();
    }

    [Fact]
    public void ReadsVariableJournalParametersAndTechRows()
    {
        Write(new SyntheticPassiveSaveFixture(journals: 3, extraJournalParameters: 7, techRows: 3));
        Read();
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
        _bytes = end;
        var witness = Read();
        Assert.True(witness.Prefix.Sandbox);
        Assert.Equal(SyntheticPassiveSaveFixture.Tick, witness.Prefix.GameTick);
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
            Read();
        else
            AssertBadSave();
    }

    [Fact]
    public void FreshLiveSampleRequiresOriginalWorldSessionRevisionAndMode()
    {
        var marker = new object();
        var captured = Live(marker)!;
        Assert.True(captured.MatchesFresh(Live(marker)));
        Assert.True(captured.MatchesFresh(Live(marker, tick: SyntheticPassiveSaveFixture.Tick + 1)));
        Assert.False(captured.MatchesFresh(captured));
        Assert.False(captured.MatchesFresh(null));
        Assert.False(captured.MatchesFresh(Live(new object())));
        Assert.False(captured.MatchesFresh(Live(marker, session: "new-session")));
        Assert.False(captured.MatchesFresh(Live(marker, revision: 8)));
        Assert.False(captured.MatchesFresh(Live(marker, tick: SyntheticPassiveSaveFixture.Tick - 1)));
        Assert.False(captured.MatchesFresh(Live(marker, seed: 1)));
        Assert.False(captured.MatchesFresh(Live(marker, effective: 1f)));
        Assert.False(captured.MatchesFresh(Live(marker, sandbox: true)));
        Assert.Null(Live(marker, session: ""));
        Assert.Null(Live(marker, revision: -1));
        Assert.Null(Live(marker, tick: -1));
        Assert.Null(Live(marker, effective: 1f));
        Assert.Null(PassiveLiveEvidence.Observe(marker, "synthetic-session", 7,
            SyntheticPassiveSaveFixture.Tick, false, null, false, 0f, 0f, 1f, 1f));
    }

    private static PassiveLiveEvidence? Live(object marker, string session = "synthetic-session", long revision = 7,
        long tick = SyntheticPassiveSaveFixture.Tick, int seed = 40203010, float effective = 0f, bool sandbox = false) =>
        PassiveLiveEvidence.Observe(marker, session, revision, tick, sandbox,
            PassiveModeWitness.DescriptorFingerprint(638987000000000000L,
                0, 10, 35, 29151, 20200403, seed, 64, 1033, 1, 1f), false, 0f, effective, 1f, 1f);

    [Fact]
    public void NativeIdentityAndLiveReadinessRequireEveryPositiveInput()
    {
        var native = PassiveModeWitness.AssemblyModuleId;
        Assert.True(PassiveModeWitness.MatchesExecutingAssembly(native, PassiveModeWitness.AssemblySha256));
        Assert.False(PassiveModeWitness.MatchesExecutingAssembly(Guid.Empty, PassiveModeWitness.AssemblySha256));
        Assert.False(PassiveModeWitness.MatchesExecutingAssembly(native, new string('0', 64)));
        Assert.True(Ready());
        Assert.False(Ready("0.10.35.29145"));
        Assert.False(Ready(thread: false));
        Assert.False(Ready(running: false));
        Assert.False(Ready(loading: true));
        Assert.False(Ready(menu: true));
        Assert.False(Ready(initialized: false));
        Assert.False(Ready(exactData: false));
        Assert.True(PassiveModeWitness.MatchesLiveBinding("synthetic-session", 7, "synthetic-session", 7));
        Assert.False(PassiveModeWitness.MatchesLiveBinding("synthetic-session", 8, "synthetic-session", 7));
        Assert.False(PassiveModeWitness.MatchesLiveBinding("next-session", 7, "synthetic-session", 7));
        Assert.False(PassiveModeWitness.MatchesLiveBinding(null, 7, "synthetic-session", 7));
        Assert.False(PassiveModeWitness.IsPassivePair(true, 0f, 0f, 1f, 1f));
        Assert.False(PassiveModeWitness.IsPassivePair(false, 0f, 0f, 1f, 0f));
        Assert.False(PassiveModeWitness.IsPassivePair(false, 0f, 1f, 1f, 1f));

        static bool Ready(string version = "0.10.35.29151", bool thread = true, bool running = true,
            bool loading = false, bool menu = false, bool initialized = true, bool exactData = true) =>
            PassiveModeWitness.IsReadyLiveSample(version, thread, running, loading, menu, initialized, exactData);
    }

    private void Write(SyntheticPassiveSaveFixture fixture) => _bytes = fixture.Bytes;

    private PassiveSaveEvidence Read(string identity = Identity)
    {
        using var stream = new MemoryStream(_bytes, writable: false);
        var prefix = OwnedSavePrefixReader.Read(stream, identity);
        return PassiveSaveReader.Read(stream, prefix, static () => { });
    }

    private void AssertBadSave(string identity = Identity) =>
        Assert.Throws<InvalidDataException>(() => Read(identity));
}
