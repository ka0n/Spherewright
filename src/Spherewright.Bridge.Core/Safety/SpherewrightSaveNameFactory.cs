using System.Text.RegularExpressions;

namespace Spherewright.Bridge.Core.Safety;

public static class SpherewrightSaveNameFactory
{
    public const string NewWorldPrefix = "Spherewright_New_";

    public const string ImportedWorldPrefix = "Spherewright_Imported_";

    private static readonly Regex ImportedWorldName = new Regex(
        @"\A" + ImportedWorldPrefix + @"[0-9]{8}_[0-9]{6}_[0-9a-f]{32}\z", RegexOptions.CultureInvariant);

    internal static bool IsImportedWorldName(string? name) => name is not null && ImportedWorldName.IsMatch(name);

    public static string CreateNewWorldName(DateTimeOffset createdAtUtc, Guid uniqueness) =>
        Create(NewWorldPrefix, createdAtUtc, uniqueness);

    public static string CreateImportedWorldName(DateTimeOffset createdAtUtc, Guid uniqueness) =>
        Create(ImportedWorldPrefix, createdAtUtc, uniqueness);

    private static string Create(string prefix, DateTimeOffset createdAtUtc, Guid uniqueness) =>
        $"{prefix}{createdAtUtc.UtcDateTime:yyyyMMdd_HHmmss}_{uniqueness:N}";
}
