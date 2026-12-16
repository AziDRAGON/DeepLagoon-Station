using Robust.Shared.Serialization;

namespace Content.Shared.Cargo.Events;

/// <summary>
/// Raised on a client request pallet sale
/// </summary>
[Serializable, NetSerializable]
public sealed class CargoPalletSellMessage : BoundUserInterfaceMessage
{
    public Guid Quote;
    public CargoPalletSellMessage(Guid quote = default) => Quote = quote;
}

[Serializable, NetSerializable]
public sealed class CargoPalletSaleQuote(Guid quote, long payment, long fullPrice, long discounted, int count,
    bool guaranteedOnly = false, string error = "") : BoundUserInterfaceMessage
{
    // An appraisal has no confirmation token and cannot authorize a sale.
    public readonly Guid Quote = quote;
    public readonly long Payment = payment, FullPrice = fullPrice, Discounted = discounted;
    public readonly int Count = count;
    public readonly bool GuaranteedOnly = guaranteedOnly;
    public readonly string Error = error;
}
