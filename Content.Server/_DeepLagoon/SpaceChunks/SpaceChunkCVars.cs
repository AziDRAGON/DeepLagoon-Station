using Robust.Shared.Configuration;

namespace Content.Server._DeepLagoon.SpaceChunks;

[CVarDefs]
public static class SpaceChunkCVars
{
    /// <summary>New asteroid generation only. Restoring a saved region is never limited.</summary>
    public static readonly CVarDef<int> AsteroidLimit = CVarDef.Create("space_chunks.asteroid_limit", 1000, CVar.SERVERONLY);
    public static readonly CVarDef<bool> Enabled = CVarDef.Create("space_chunks.enabled", true, CVar.SERVERONLY);
    public static readonly CVarDef<float> IdleSeconds = CVarDef.Create("space_chunks.idle_seconds", 120f, CVar.SERVERONLY);
    public static readonly CVarDef<float> WarmRange = CVarDef.Create("space_chunks.warm_range", 1024f, CVar.SERVERONLY);
    public static readonly CVarDef<float> LookaheadSeconds = CVarDef.Create("space_chunks.lookahead_seconds", 10f, CVar.SERVERONLY);
    public static readonly CVarDef<float> BudgetMs = CVarDef.Create("space_chunks.work_budget_ms", .5f, CVar.SERVERONLY);
    public static readonly CVarDef<int> MaximumEntities = CVarDef.Create("space_chunks.max_snapshot_entities", 10000, CVar.SERVERONLY);
}
