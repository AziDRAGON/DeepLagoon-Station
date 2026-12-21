using System.Globalization;
using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.VendingMachines;
using Content.Shared._NF.Bank;
using Content.Shared.Labels.Components;
using Content.Shared.VendingMachines;
using Robust.Shared.Prototypes;

namespace Content.Client._DeepLagoon.VendingMachines;

/// <summary>Prototype catalogue only: previews must not start arbitrary entities and their gameplay systems.</summary>
public sealed class VendingMachineTguiData(IEntityManager entities)
{
    private readonly IPrototypeManager _prototypes = IoCManager.Resolve<IPrototypeManager>();
    private static TguiSpriteImages _images => TguiSpriteImages.Shared;

    public static string Key(VendingMachineInventoryEntry entry) => $"{(int) entry.Type}:{entry.ID}";

    public void Reset() => _images.Reset();

    private int _lastPresentation;
    private int _lastSequence = -1;

    public bool AcceptPurchase(TguiActionData data, int presentation, VendingMachineInventoryEntry entry, bool requiresCash)
    {
        if (!data.TryInt("presentation", out var shown) || shown != presentation ||
            !data.TryInt("_sequence", out var sequence) || sequence < 0 ||
            (shown == _lastPresentation && sequence <= _lastSequence))
            return false;

        _lastPresentation = shown;
        _lastSequence = sequence;
        // An estimated price may be shown before replication, but it cannot authorize a paid purchase.
        var price = requiresCash || entry.Currency == "LC" ? entry.Price : 0;
        return entry.Amount > 0 && data.String("id") == entry.ID &&
               data.TryInt("type", out var type) && type == (int) entry.Type &&
               data.TryInt("price", out var quoted) && quoted == price && data.String("currency") == entry.Currency;
    }

    public string BuildStatic(IEnumerable<VendingMachineInventoryEntry> inventory, float modifier, bool requiresCash,
        VendingMachineInventoryPrototype? pack = null)
    {
        var items = new List<TguiData>();
        var entries = inventory.Select(entry => (Entry: entry, Category: pack?.CategoryIndex(entry) ?? int.MaxValue));
        var categorized = pack?.Categories.Count > 0;
        if (categorized)
            entries = entries.OrderBy(item => item.Category);

        var visibleCategories = new HashSet<int>();
        foreach (var (entry, category) in entries)
        {
            if (!_prototypes.TryIndex<EntityPrototype>(entry.ID, out var prototype))
                continue;

            var needsQuote = requiresCash || entry.Currency == "LC";
            var price = needsQuote
                ? entry.Price ?? VendingMachinePricing.GetPrice(prototype, modifier, _prototypes, entities) : 0;
            var priceText = entry.Currency == "LC" ? $"{price} LC"
                : price == 0 ? Loc.GetString("dl-vending-free") : BankSystemExtensions.ToSpesoString(price);
            var item = new TguiData().String("key", Key(entry)).String("id", entry.ID).Number("type", (int) entry.Type)
                .String("name", ItemName(prototype)).String("description", prototype.Description)
                .Number("price", price).String("priceText", priceText).String("currency", entry.Currency)
                .String("code", SlotCode(items.Count));
            if (categorized)
            {
                item.Number("category", category);
                visibleCategories.Add(category);
            }
            if (needsQuote && entry.Price == null)
                item.Bool("pricePending", true);
            // Only the three initially visible rows travel with the catalogue.
            if (items.Count < 9)
                item.Array("layers", _images.Item(entry.ID));
            items.Add(item);
        }

        var labels = new TguiData();
        foreach (var key in new[] { "subtitle", "catalogue", "categories", "preview", "balance", "no-account", "cash", "free", "buy",
                     "unavailable", "remaining", "unlimited", "empty", "no-results", "select", "chute", "off", "broken",
                     "busy", "denied", "no-image", "payment", "payment-lc", "search" })
            labels.String(key, Loc.GetString("dl-vending-" + key));

        var data = new TguiData().Array("items", items).Object("labels", labels);
        if (categorized)
            data.Array("categories", VendingMachineCategoryTabs.GetVisible(pack, visibleCategories).Select(category =>
                new TguiData().Number("id", category.Id).String("name", category.Name)));
        return data.ToString();
    }

    private static string ItemName(EntityPrototype prototype)
    {
        if (!prototype.TryGetComponent<LabelComponent>(out var label) || string.IsNullOrEmpty(label.CurrentLabel))
            return prototype.Name;

        var text = Loc.TryGetString(label.CurrentLabel, out var localized) ? localized : label.CurrentLabel;
        return Loc.GetString("comp-label-format", ("baseName", prototype.Name), ("label", text));
    }

    // Three positions per shelf; extend past Z for machines with unusually large catalogues.
    private static string SlotCode(int index)
    {
        var row = index / 3 + 1;
        var letters = "";
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        while (row > 0)
        {
            row--;
            // Keep both concatenation operands as strings; Roslyn's char fast path uses forbidden spans.
            letters = alphabet.Substring(row % 26, 1) + letters;
            row /= 26;
        }
        return letters + (index % 3 + 1).ToString(CultureInfo.InvariantCulture);
    }

    public static IEnumerable<TguiData> Stock(IEnumerable<VendingMachineInventoryEntry> inventory) => inventory.Select(entry =>
        new TguiData().String("key", Key(entry)).Bool("available", entry.Amount > 0)
            .Bool("unlimited", entry.Amount == uint.MaxValue).String("amount", entry.Amount.ToString(CultureInfo.InvariantCulture)));

    public string BuildIcons(IEnumerable<string> ids) => "{\"data\":" + new TguiData().Object("iconBatch", new TguiData()
        .Array("icons", ids.Where(id => _prototypes.HasIndex<EntityPrototype>(id)).Select(id =>
            new TguiData().String("id", id).Array("layers", _images.Item(id))))) + "}";
}
