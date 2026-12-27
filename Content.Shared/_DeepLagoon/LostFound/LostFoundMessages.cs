using Robust.Shared.Serialization;

namespace Content.Shared._DeepLagoon.LostFound;

[Serializable, NetSerializable]
public enum LostFoundUiKey : byte { Key }

[Serializable, NetSerializable]
public enum LostFoundTab : byte { Outpost, Shuttle }

[Serializable, NetSerializable]
public sealed class LostFoundQuery(string search, int page, LostFoundTab tab = LostFoundTab.Outpost) : BoundUserInterfaceMessage
{
    public readonly string Search = search;
    public readonly int Page = page;
    public readonly LostFoundTab Tab = tab;
}

[Serializable, NetSerializable]
public sealed class LostFoundClaim(Guid id) : BoundUserInterfaceMessage
{
    public readonly Guid Id = id;
}

// Do not use shared BUI state for these rows. The caller's reservations are private.
[Serializable, NetSerializable]
public sealed record LostFoundRow(Guid Id, string Name, string Prototype, int Count, string Area,
    int ReservedSeconds, int RemainingSeconds);

[Serializable, NetSerializable]
public sealed class LostFoundPage : BoundUserInterfaceMessage
{
    public const int SearchLimit = 64;
    public LostFoundTab Tab;
    public string Search = "";
    public string Message = "";
    public bool Online;
    public int Page;
    public int Pages = 1;
    public LostFoundRow[] Rows = [];
}
