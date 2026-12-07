using System.Text;

namespace Spherewright.Bridge.Core.Tests;

// Derived independently from native Export calls, using typed writes and
// nonempty variable-length rows. The tail stands in for the rest of GameData.
internal sealed class SyntheticPassiveSaveFixture
{
    internal const string Identity = "synthetic-passive-checkpoint";
    internal const long Tick = 123456;
    internal byte[] Bytes { get; }
    internal Dictionary<string, int> Offsets { get; } = new(StringComparer.Ordinal);

    internal SyntheticPassiveSaveFixture(float configured = 0f, float effective = 0f,
        int astroRows = 2, int journals = 2, bool reverseAchievements = false)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes("VFSAVE"));
        w.Write(0L);
        Mark("header", 7);
        Offsets.Add("headerSandbox", (int)stream.Position); w.Write(false);
        Offsets.Add("headerPeaceful", (int)stream.Position); w.Write(false);
        foreach (var value in new[] { 0, 10, 35 }) w.Write(value);
        Mark("build", 29151);
        w.Write(Tick); w.Write(638989000000000000L);
        w.Write(8); w.Write(new byte[8]);
        Account(w);
        w.Write(55UL);
        Mark("data", 13); Mark("patch", 23);
        Account(w); w.Write(Identity);

        Mark("descriptor", 10);
        w.Write(638987000000000000L);
        foreach (var value in new[] { 0, 10, 35, 29151, 20200403, 40203010, 64, 1033, 1 }) w.Write(value);
        w.Write(1f);
        Mark("themeCount", 2); w.Write(11); w.Write(12);
        w.Write(true);
        Offsets.Add("descPeaceful", (int)stream.Position); w.Write(false);
        Offsets.Add("descSandbox", (int)stream.Position); w.Write(false);
        Settings("configured", configured);
        w.Write(3);
        Offsets.Add("bodyTick", (int)stream.Position); w.Write(Tick);

        Mark("achievements", 0); Mark("achievementCount", 2);
        if (reverseAchievements) { Shield(); Fractionator(); }
        else { Fractionator(); Shield(); }

        Mark("preferences", 21);
        for (var index = 0; index < 3; index++) w.Write(1.0); // Camera position.
        for (var index = 0; index < 4; index++) w.Write(1f); // Rotation.
        foreach (int brush in new[] { 1, 2, 3, 4 }) w.Write(brush);
        w.Write(false); // Bury veins.
        Pairs(w, 5000, 3); // Replicator ID/multiplier.
        for (var index = 0; index < 7; index++) w.Write(index % 2 == 0);
        Ints(w, 1, 4, 17); // Tutorials shown.
        Mark("namedAstros", astroRows);
        for (var index = 0; index < astroRows; index++)
        {
            w.Write(101 + index);
            if (index == 0) Offsets.Add("astroString", (int)stream.Position);
            w.Write(index == 0 ? new string('é', 75) : "R");
        }
        Pairs(w, 1, 2, 3, 123); // Pick filter pairs.
        Ints(w, 99); // Enemy drop bans.
        Ints(w, 12, 4); // Tracked enemy clusters.

        w.Write(4); // Upgrade level.
        w.Write((short)2); w.Write((short)7);
        w.Write(true); w.Write(false); w.Write(true);
        w.Write((short)1); w.Write((short)4);
        for (var index = 0; index < 15; index++) w.Write(index % 2 != 0); // Dismantle through tech tree.
        w.Write(3); w.Write(4); w.Write(5); // Turret/time/fast batch.
        w.Write(false); w.Write(true); w.Write(false);
        Mark("filter", 1); w.Write(1); w.Write(101); w.Write("tag");
        Ints(w, 1010, 1002, 2003);
        w.Write(2); w.Write("search"); w.Write(4);
        Ints(w, 102, 103);
        w.Write(10102L); w.Write(120L); w.Write(101); w.Write(1022L); w.Write(102);
        w.Write(2); w.Write(1); // Fog and goal UI state.
        Ints(w, 2, 3, 4); // Color panel.
        w.Write(true); w.Write(false); w.Write(true); w.Write(3);
        Pairs(w, 100, -1); // Vein highlight mask pair, last has the same width as UInt32.
        Ints(w, 102, 103);

        Mark("history", 20);
        for (var index = 0; index < 4; index++) Ints(w, 100 + index, 200 + index);
        Pairs(w, 50, 0, 51, 2); // Feature key/value rows.
        Mark("journalSystem", 0); Mark("journals", journals);
        for (var index = 0; index < journals; index++)
        {
            if (index == 0) Mark("journalEntry", 0);
            else w.Write(0);
            w.Write(20 + index); w.Write(2); w.Write(0L); w.Write(1234L);
        }
        Mark("techCount", 1);
        w.Write(1001); w.Write(true); w.Write(2); w.Write(3);
        w.Write(100L); w.Write(200L); w.Write(0L);
        w.Write(true); w.Write(1001);
        Ints(w, 1001, 1002, 0);

        // History Export, IL_02a2–IL_0566. Types are listed in exporter order.
        foreach (var field in ("iii ff b iii bb f ii b ff i fff b i ff i fff iii f i l b iii " +
                               "ffff l ff ii fffffffffff l").Replace(" ", string.Empty))
        {
            switch (field)
            {
                case 'i': w.Write(11); break;
                case 'f': w.Write(1f); break;
                case 'b': w.Write(true); break;
                case 'l': w.Write(0L); break;
            }
        }
        Settings("effective", effective);
        w.Write(0); w.Write(0); w.Write(false); w.Write(false); // History's property section and trailer.
        w.Write(0x1234ABCD); // The remainder of GameData is opaque to this fixture.
        stream.Position = 6;
        w.Write(stream.Length);
        Bytes = stream.ToArray();

        void Mark(string name, int value)
        {
            Offsets.Add(name, (int)stream.Position);
            w.Write(value);
        }

        void Settings(string name, float aggression)
        {
            Mark(name + "Settings", 0);
            Offsets.Add(name + "Value", (int)stream.Position);
            w.Write(aggression); w.Write(0f); w.Write(1f); w.Write(1f);
            Offsets.Add(name + "Density", (int)stream.Position);
            w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f);
        }

        void Fractionator()
        {
            Mark("fractionatorId", 73);
            w.Write((short)73);
            Offsets.Add("fractionatorVersion", (int)stream.Position);
            w.Write((short)0); w.Write(29L); w.Write(4); Mark("factoryCount", 2);
            for (var index = 0; index < 1200; index++) w.Write((long)index);
            w.Write(12L); w.Write(0L);
        }

        void Shield()
        {
            w.Write(116); Mark("shieldVersion", 0); w.Write(116); w.Write(4);
            w.Write(3); w.Write(100L); w.Write(200L); w.Write(0L);
        }
    }

    private static void Account(BinaryWriter w)
    {
        w.Write(0); w.Write(1); w.Write(777UL); w.Write("synthetic");
    }

    private static void Ints(BinaryWriter w, params int[] values)
    {
        w.Write(values.Length);
        foreach (var value in values) w.Write(value);
    }

    private static void Pairs(BinaryWriter w, params int[] values)
    {
        w.Write(values.Length / 2);
        foreach (var value in values) w.Write(value);
    }
}
