using Robust.Shared.Configuration;

namespace Content.Server._DeepLagoon.Persistence;

[CVarDefs]
public sealed class FactionServerTransferCVars
{
    public static readonly CVarDef<bool> BlockCrossRoundTransfer = CVarDef.Create(
        "persistence.block_faction_server_transfer", false, CVar.SERVERONLY,
        "Block cross-round transfer of faction research servers and their flatpacks. Mercenary equipment is exempt.");
}
