namespace Content.Shared.Database;

public static class SectorTravelRules
{
    public const int Toll = 5000;
    public const int PirateReward = 10000;
    public const int Branches = 12;
    public const int Rings = 8;
    public const string DeepPrefix = "deep-";

    // Zero is the temporary safe corridor, including on normally dangerous lanes.
    public static bool Dangerous(double activity, bool marked) => activity > .2 || marked && activity > 0;
    public static int Pirates(double activity) => Math.Clamp(1 + (int)(activity * 3), 1, 3);

    public static string Node(int branch, long depth) => depth == 0
        ? $"sector-{Rings - 1}-{branch}"
        : $"{DeepPrefix}{branch}-{depth}";

    public static bool Deep(string id) => id.StartsWith(DeepPrefix, StringComparison.Ordinal);

    public static uint Hash(string text, int seed)
    {
        var value = 2166136261u ^ (uint)seed;
        foreach (var c in text) value = (value ^ c) * 16777619u;
        return value;
    }

    public static int PlanetCount(string sector, int seed) => 3 + (int)(Hash(sector + "/planets", seed) % 4);
}
