using System.Text;

namespace Spherewright.Bridge.Core.Safety;

// Only the researched writer sequence through the second CombatSettings block.
// No native object import, payload reconstruction or lookup in user data.
public static class PassiveSaveReader
{
    private const int MaximumPrefixBytes = 32 * 1024 * 1024;
    private const int MaximumRecordsToVisit = 65_536;
    private const int MaximumItemsInCountedSpan = 1_000_000;
    private const int MaximumStringBytes = 4096;

    /// <summary>
    /// Reads bounded mode evidence. The trusted caller must hold the exact stream that supplied
    /// the prefix continuously, with writes and deletion excluded, and supply its verification
    /// budget check. Prefix values alone cannot establish that the stream is the same file.
    /// </summary>
    public static PassiveSaveEvidence Read(Stream stream, OwnedSavePrefixEvidence prefix, Action checkBudget) =>
        ReadCore(stream, prefix, checkBudget, writerHandle: false);

    // The successful exclusive writer transfers its original flushed stream.
    // The worker is its sole owner and uses this handle only for reading.
    internal static PassiveSaveEvidence ReadHeldWriter(FileStream stream, OwnedSavePrefixEvidence prefix, Action checkBudget) =>
        ReadCore(stream, prefix, checkBudget, writerHandle: true);

    private static PassiveSaveEvidence ReadCore(Stream stream, OwnedSavePrefixEvidence prefix, Action checkBudget, bool writerHandle)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        if (prefix is null) throw new ArgumentNullException(nameof(prefix));
        if (checkBudget is null) throw new ArgumentNullException(nameof(checkBudget));
        if (!stream.CanRead || !stream.CanSeek || (stream.CanWrite && !writerHandle))
            throw new ArgumentException("A readable, seekable, read-only stream is required.", nameof(stream));

        checkBudget();
        // OwnedSavePrefixReader at this version already checked v7/v13/patch 23/descriptor 10.
        if (prefix.GameVersion != PassiveModeWitness.GameVersion || !prefix.MatchesExpectedIdentity
            || !prefix.EmbeddedIdentityPresent || prefix.FileLength != stream.Length
            || prefix.PrefixEnd <= 0 || prefix.PrefixEnd >= prefix.FileLength)
            throw new InvalidDataException("Unsupported Passive save version, prefix or embedded identity.");

        var initialPosition = stream.Position;
        try
        {
            stream.Position = prefix.PrefixEnd;
            using var cursor = new Cursor(stream, checkBudget);
            return new PassiveSaveEvidence(prefix, ReadDescriptorFingerprint(cursor, prefix, checkBudget));
        }
        finally
        {
            stream.Position = initialPosition;
        }
    }

    private static string ReadDescriptorFingerprint(Cursor cursor, OwnedSavePrefixEvidence prefix, Action checkBudget)
    {
        var descriptor = PassiveModeWitness.DescriptorFingerprint(
            cursor.ReadInt64(), cursor.ReadInt32(), cursor.ReadInt32(), cursor.ReadInt32(), cursor.ReadInt32(),
            cursor.ReadInt32(), cursor.ReadInt32(), cursor.ReadInt32(), cursor.ReadInt32(), cursor.ReadInt32(),
            cursor.ReadSingle());
        if (descriptor is null)
            throw new InvalidDataException("The saved descriptor has missing or invalid initialization evidence.");
        cursor.SkipCounted(sizeof(int)); // Themes.
        cursor.ReadBoolean(); // Achievements.
        var peaceful = cursor.ReadBoolean();
        if (peaceful != prefix.Peaceful || cursor.ReadBoolean() != prefix.Sandbox)
            throw new InvalidDataException("The header and descriptor mode flags disagree.");
        var configured = ReadCombatSettings(cursor);
        cursor.Skip(sizeof(int)); // goalLevel.
        if (cursor.ReadInt64() != prefix.GameTick)
            throw new InvalidDataException("The header and body save ticks disagree.");

        SkipAchievements(cursor);
        SkipPreferences(cursor);
        var effective = ReadHistoryCombatSettings(cursor);
        checkBudget();
        if (!PassiveModeWitness.IsPassivePair(peaceful,
                configured.Aggressiveness, effective.Aggressiveness, configured.Density, effective.Density))
            throw new InvalidDataException("The saved mode does not provide both Passive values.");
        return descriptor;
    }

    private static (float Aggressiveness, float Density) ReadCombatSettings(Cursor cursor)
    {
        cursor.ExpectVersion(0);
        var aggressiveness = cursor.ReadSingle();
        cursor.Skip(3 * sizeof(float)); // initialLevel, initialGrowth, initialColonize.
        var density = cursor.ReadSingle();
        cursor.Skip(4 * sizeof(float)); // Growth speed, power threat, battle threat, battle experience.
        return (aggressiveness, density);
    }

    private static void SkipAchievements(Cursor cursor)
    {
        cursor.ExpectVersion(0);
        var count = cursor.ReadVisitCount();
        if (count > 2)
            throw new InvalidDataException("Too many runtime achievement payloads for this asset.");
        var seen = 0;
        for (var index = 0; index < count; index++)
        {
            // Dispatch by the verified 29151 AchievementProtoSet, not payload signatures.
            switch (cursor.ReadInt32())
            {
                case 73: // AchievementRuntimeData_Fractinator.
                    if ((seen & 1) != 0 || cursor.ReadInt16() != 73 || cursor.ReadInt16() != 0)
                        throw new InvalidDataException("Invalid fractionator achievement record.");
                    seen |= 1;
                    cursor.Skip(sizeof(long)); // progress.
                    var capacity = cursor.ReadCount();
                    var factories = cursor.ReadCount();
                    if (factories > capacity)
                        throw new InvalidDataException("Invalid fractionator sample capacity.");
                    cursor.Skip((long)factories * (600 + 1) * sizeof(long)); // heavyHydSamp then productFix.
                    break;
                case 116: // AchievementRuntimeData_MechaShieldResist.
                    if ((seen & 2) != 0)
                        throw new InvalidDataException("Duplicate mecha-shield achievement record.");
                    seen |= 2;
                    cursor.ExpectVersion(0);
                    if (cursor.ReadInt32() != 116)
                        throw new InvalidDataException("Invalid mecha-shield achievement record.");
                    cursor.Skip(sizeof(int)); // timer.
                    cursor.SkipCounted(sizeof(long)); // historyResist.
                    break;
                default:
                    throw new InvalidDataException("Unknown achievement payload.");
            }
        }
    }

    private static void SkipPreferences(Cursor cursor)
    {
        cursor.ExpectVersion(21);
        cursor.Skip(56); // Camera transform and reform brush fields.
        cursor.ReadBoolean(); // Bury veins.
        cursor.SkipCounted(8); // Replicator multipliers.
        cursor.ReadBooleans(7); // Detail flags.
        cursor.SkipCounted(4); // Tutorial flags.
        var namedAstros = cursor.ReadVisitCount();
        for (var index = 0; index < namedAstros; index++)
        {
            cursor.Skip(4);
            cursor.SkipString();
        }
        cursor.SkipCounted(8); // Pick filters.
        cursor.SkipCounted(4); // Enemy drop bans.
        cursor.SkipCounted(4); // Tracked enemy clusters.
        // 45 bytes from upgradeLevel through sandbox controls.
        cursor.Skip(8);
        cursor.ReadBooleans(3);
        cursor.Skip(4);
        cursor.ReadBooleans(15);
        cursor.Skip(12);
        cursor.ReadBooleans(3);

        cursor.ExpectVersion(1); // ControlPanelFilter (first field of SaveUIControlPanelWindowPrefs).
        cursor.Skip(8); // typeFilter and astroFilter.
        cursor.SkipString(); // tagFilter.
        cursor.SkipCounted(4); // itemsFilter.
        cursor.Skip(4); // stateFilter.
        cursor.SkipString(); // searchFilter.
        cursor.Skip(4); // sortMethod.
        cursor.SkipCounted(4); // Expanded astros.
        cursor.Skip(32); // Five control-panel pairing fields.
        cursor.Skip(8); // Fog monitor and goal panel.
        cursor.SkipCounted(4); // Color panel.
        cursor.ReadBooleans(3); // Dashboard and signal-picker.
        cursor.Skip(4); // Mineral alert.
        cursor.SkipCounted(8); // Vein highlight masks.
        cursor.SkipCounted(4); // Prebuild warning planets.
    }

    private static (float Aggressiveness, float Density) ReadHistoryCombatSettings(Cursor cursor)
    {
        cursor.ExpectVersion(20);
        cursor.SkipCounted(4); // Recipes.
        cursor.SkipCounted(4); // Enemy drops.
        cursor.SkipCounted(4); // Tutorials.
        cursor.SkipCounted(4); // Feature keys.
        cursor.SkipCounted(8); // Feature values.
        cursor.ExpectVersion(0); // JournalSystem.
        var journals = cursor.ReadVisitCount();
        for (var index = 0; index < journals; index++)
        {
            cursor.ExpectVersion(0); // JournalData.
            cursor.Skip(4); // Pattern ID, independent of serialized parameter count.
            cursor.SkipCounted(8); // Parameters.
        }
        var techRows = cursor.ReadVisitCount();
        for (var index = 0; index < techRows; index++)
        {
            cursor.Skip(4); // Key.
            cursor.ReadBoolean(); // Unlocked.
            cursor.Skip(32); // Two levels and three Int64s.
        }
        cursor.ReadBoolean(); // Auto-manage.
        cursor.Skip(4); // Current tech.
        cursor.SkipCounted(4); // Tech queue capacity and its slots.

        // 234 bytes from universeObserveLevel through dfTruceTimer.
        // Boolean bytes start at offsets 20, 33, 34, 47, 72 and 129 within this span.
        cursor.Skip(20);
        cursor.ReadBoolean();
        cursor.Skip(12);
        cursor.ReadBooleans(2);
        cursor.Skip(12);
        cursor.ReadBoolean();
        cursor.Skip(24);
        cursor.ReadBoolean();
        cursor.Skip(56);
        cursor.ReadBoolean();
        cursor.Skip(104);
        return ReadCombatSettings(cursor);
    }

    private sealed class Cursor : IDisposable
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private readonly BinaryReader _reader;
        private readonly Action _checkBudget;
        private byte[]? _stringBytes;
        private readonly long _limit;
        private int _remainingVisits = MaximumRecordsToVisit;

        internal Cursor(Stream stream, Action checkBudget)
        {
            _reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            _checkBudget = checkBudget;
            _limit = Math.Min(stream.Length, MaximumPrefixBytes);
        }

        private void Require(long bytes)
        {
            _checkBudget();
            if (bytes < 0 || bytes > _limit - _reader.BaseStream.Position)
                throw new InvalidDataException("The Passive layout exceeds its structural byte limit or is truncated.");
        }

        internal void Skip(long bytes) { Require(bytes); _reader.BaseStream.Seek(bytes, SeekOrigin.Current); }
        internal short ReadInt16() { Require(2); return _reader.ReadInt16(); }
        internal int ReadInt32() { Require(4); return _reader.ReadInt32(); }
        internal long ReadInt64() { Require(8); return _reader.ReadInt64(); }
        internal float ReadSingle() { Require(4); return _reader.ReadSingle(); }

        internal bool ReadBoolean()
        {
            Require(1);
            var value = _reader.ReadByte();
            if (value > 1) throw new InvalidDataException("Invalid native Boolean.");
            return value == 1;
        }

        internal void ReadBooleans(int count)
        {
            for (var index = 0; index < count; index++)
                ReadBoolean();
        }

        internal void ExpectVersion(int expected)
        {
            if (ReadInt32() != expected) throw new InvalidDataException("Unsupported Passive layout marker.");
        }

        internal int ReadCount()
        {
            var count = ReadInt32();
            if (count < 0 || count > MaximumItemsInCountedSpan)
                throw new InvalidDataException("Invalid Passive layout count.");
            return count;
        }

        internal int ReadVisitCount()
        {
            var count = ReadCount();
            if (count > _remainingVisits)
                throw new InvalidDataException("The Passive layout exceeds its aggregate record budget.");
            _remainingVisits -= count;
            return count;
        }

        internal void SkipCounted(int width) => Skip((long)ReadCount() * width);

        internal void SkipString()
        {
            // BinaryWriter's 7-bit byte length; 4096 needs at most two bytes.
            Require(1);
            var first = _reader.ReadByte();
            var length = (int)first;
            if (first >= 128)
            {
                Require(1);
                var second = _reader.ReadByte();
                length = (first & 127) | (second << 7);
                if (second == 0 || length > MaximumStringBytes)
                    throw new InvalidDataException("Invalid Passive layout string length.");
            }
            Require(length);
            if (length == 0) return;
            _stringBytes ??= new byte[MaximumStringBytes];
            var total = 0;
            while (total < length)
            {
                _checkBudget();
                var actual = _reader.Read(_stringBytes, total, length - total);
                if (actual == 0) throw new EndOfStreamException();
                total += actual;
            }
            try { StrictUtf8.GetCharCount(_stringBytes, 0, length); }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("Invalid Passive layout UTF-8 string.");
            }
        }

        public void Dispose() => _reader.Dispose();
    }
}

/// <summary>Bounded Passive evidence covering the supplied identity prefix and both mode records.</summary>
public sealed class PassiveSaveEvidence
{
    internal PassiveSaveEvidence(OwnedSavePrefixEvidence prefix, string descriptorFingerprint)
    {
        Prefix = prefix;
        DescriptorFingerprint = descriptorFingerprint;
    }

    public OwnedSavePrefixEvidence Prefix { get; }
    public string DescriptorFingerprint { get; }
    public string Layout => PassiveModeWitness.Layout;
}
