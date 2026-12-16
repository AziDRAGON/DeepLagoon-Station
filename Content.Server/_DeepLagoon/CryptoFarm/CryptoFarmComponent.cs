namespace Content.Server._DeepLagoon.CryptoFarm;

[RegisterComponent]
public sealed partial class CryptoFarmComponent : Component
{
    /// <summary>Legacy physical coins remain recoverable; new mining pays the bound wallet.</summary>
    [DataField] public int Capacity = 15;

    [DataField] public Guid WalletUser;
    [DataField] public int WalletProfileId;
    [DataField] public string WalletCharacter = string.Empty;

    // The recipient is frozen when work is earned. These fields survive parking, including a lost DB reply.
    [DataField] public Guid MiningOperation;
    [DataField] public Guid MiningUser;
    [DataField] public int MiningProfileId;

    // A dedicated service reservoir, saved with the farm, including parked grids.
    [DataField] public double LubricantUnits;
    [DataField] public double CoolantUnits;

    public double CoolantVolume => LubricantUnits + CoolantUnits;
    public double GetRemainingCoolantSeconds(CryptoFarmSettings? settings = null)
    {
        var balance = settings ?? CryptoFarmSettings.Default;
        return LubricantUnits * balance.LubricantSecondsPerUnit + CoolantUnits * balance.CoolantSecondsPerUnit;
    }

    [DataField] public bool Broken;
    [DataField] public double LubricantWorkSeconds;
    [DataField] public double CoolantWorkSeconds;

    public bool IsBound => WalletUser != Guid.Empty && WalletProfileId > 0;
    public bool HasPendingMining => MiningOperation != Guid.Empty;
}
