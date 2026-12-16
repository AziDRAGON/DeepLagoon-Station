using Content.Shared.Eui;
using Robust.Shared.Serialization;

namespace Content.Shared._DeepLagoon.CryptoFarm;

[Serializable, NetSerializable]
public sealed class CryptoFarmRepairState : EuiStateBase
{
    public Guid Challenge;
    public string[] Tasks = Array.Empty<string>();
    public int Step;
    public bool Failed;
}

[Serializable, NetSerializable]
public sealed class CryptoFarmRepairAnswer(Guid challenge, int step, int answer) : EuiMessageBase
{
    public Guid Challenge = challenge;
    public int Step = step;
    public int Answer = answer;
}
