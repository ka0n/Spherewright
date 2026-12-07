using System.Diagnostics;

namespace Spherewright.Bridge.Core.Safety;

// Only the researched writer sequence through the second CombatSettings block.
// No native object import, payload reconstruction or lookup in user data.
internal static class ExperimentalPassiveSaveLayout
{
    private const int MaximumPrefixBytes = 32 * 1024 * 1024;
    private const int MaximumRecordsToVisit = 65_536;
    private const int MaximumItemsInCountedSpan = 1_000_000;
    private const int MaximumStringBytes = 4096;

    internal static void RequirePassive(Stream stream, OwnedSavePrefixEvidence prefix, Stopwatch verificationTimer)
    {
        if (prefix.GameVersion != ExperimentalPassiveWitness.GameVersion || !prefix.MatchesExpectedIdentity)
            throw new InvalidDataException("Unsupported Passive save version or embedded identity.");

        // OwnedSavePrefixReader at this version already verified v7/v13/patch 23/descriptor 10.
        stream.Position = prefix.PrefixEnd;
        using var cursor = new Cursor(stream, verificationTimer);
        var creationTicks = cursor.ReadInt64();
        cursor.Skip(4 * sizeof(int) + 2 * sizeof(int)); // Creation version, galaxyAlgo and galaxySeed.
        var starCount = cursor.ReadInt32();
        cursor.Skip(2 * sizeof(int)); // starNameLCID and playerProto.
        var resourceMultiplier = cursor.ReadSingle();
        if (creationTicks <= 0 || creationTicks > DateTime.MaxValue.Ticks || starCount <= 0
            || !(resourceMultiplier > 0f) || float.IsInfinity(resourceMultiplier))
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
        cursor.CheckElapsed();
        if (!ExperimentalPassiveWitness.IsPassivePair(peaceful,
                configured.Aggressiveness, effective.Aggressiveness, configured.Density, effective.Density))
            throw new InvalidDataException("The saved mode does not provide both Passive values.");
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
        cursor.Skip(57); // Camera transform and reform brush fields, Export IL_0014–IL_00b6.
        cursor.SkipCounted(8); // Replicator multipliers.
        cursor.Skip(7); // Detail flags.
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
        cursor.Skip(45); // Upgrade/dismantle/blueprint/sandbox preferences, IL_0140–IL_0294.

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
        cursor.Skip(7); // Dashboard, signal-picker and mineral alert.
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
        cursor.SkipCounted(37); // Tech key, unlocked, two levels and three Int64s.
        cursor.Skip(5); // Auto-manage flag and current tech.
        cursor.SkipCounted(4); // Tech queue capacity and its slots.
        cursor.Skip(234); // Fixed history fields, universeObserveLevel through dfTruceTimer.
        return ReadCombatSettings(cursor);
    }

    private sealed class Cursor : IDisposable
    {
        private readonly BinaryReader _reader;
        private readonly Stopwatch _timer;
        private readonly long _limit;
        private int _remainingVisits = MaximumRecordsToVisit;

        internal Cursor(Stream stream, Stopwatch timer)
        {
            _reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            _timer = timer;
            _limit = Math.Min(stream.Length, MaximumPrefixBytes);
        }

        internal void CheckElapsed()
        {
            if (_timer.Elapsed >= TimeSpan.FromSeconds(2))
                throw new InvalidDataException("Combined verification exceeded the two-second work budget.");
        }

        private void Require(long bytes)
        {
            CheckElapsed();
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
            if (first < 128) { Skip(first); return; }
            Require(1);
            var second = _reader.ReadByte();
            var length = (first & 127) | (second << 7);
            if (second == 0 || length > MaximumStringBytes)
                throw new InvalidDataException("Invalid Passive layout string length.");
            Skip(length);
        }

        public void Dispose() => _reader.Dispose();
    }
}
