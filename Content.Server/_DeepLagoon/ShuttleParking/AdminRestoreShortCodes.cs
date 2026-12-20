namespace Content.Server._DeepLagoon.ShuttleParking;

internal sealed class AdminRestoreShortCodes
{
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly Dictionary<string, Selection> _selections = new(StringComparer.OrdinalIgnoreCase);

    internal sealed record Selection(Guid? Admin, string OwnerName, ParkingStore.AdminRestoreSource Source, TimeSpan Expires);

    internal string Add(Guid? admin, string ownerName, ParkingStore.AdminRestoreSource source, TimeSpan now)
    {
        var selection = new Selection(admin, ownerName, source, now + Lifetime);
        string code;
        do
        {
            code = new string(Random.Shared.GetItems(Alphabet.AsSpan(), 6));
        } while (!_selections.TryAdd(code, selection));

        return code;
    }

    internal Selection? Find(Guid? admin, string code, TimeSpan now)
    {
        return _selections.TryGetValue(code, out var selection) && selection.Admin == admin && selection.Expires > now
            ? selection
            : null;
    }

    internal IEnumerable<KeyValuePair<string, Selection>> ForAdmin(Guid? admin)
    {
        foreach (var pair in _selections)
        {
            if (pair.Value.Admin == admin)
                yield return pair;
        }
    }

    internal void RemoveExpired(TimeSpan now)
    {
        foreach (var (code, selection) in _selections)
        {
            if (selection.Expires <= now)
                _selections.Remove(code);
        }
    }
}
