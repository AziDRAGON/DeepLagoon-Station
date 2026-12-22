using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._NF.Bank;
using Content.Shared.Inventory;

namespace Content.Client.Lobby.UI.Loadouts;

public sealed partial class PersonalLoadoutEditor
{
    // The full equipment browser owns its filters. A quick choice must never
    // change those filters, move its category cursor or raise SlotOpened.
    private SlotDefinition? PickerSlot(EntityUid preview, string name)
    {
        if (!_entities.EntityExists(preview) || !_entities.System<InventorySystem>().TryGetSlots(preview, out var slots))
            return null;
        return FilterPreviewSlots(slots).FirstOrDefault(s => s.Name == name);
    }

    private static void AddRows(TguiData data, string key, IEnumerable<string> rows)
    {
        data.Array(key, builder =>
        {
            var first = true;
            foreach (var row in rows)
            {
                if (!first) builder.Append(',');
                first = false;
                builder.Append(row);
            }
        });
    }

    internal bool AddPickerChoices(TguiData data, EntityUid preview, string target, bool hand)
    {
        if (_profile == null) return false;
        PrepareAccess(_profile);
        var system = _entities.System<PersonalLoadoutSystem>();
        var slot = hand ? null : PickerSlot(preview, target);
        if (hand ? !system.StartingHands(_profile).Any(h => h.Name == target) : slot == null)
            return false;

        PrepareJobCatalog();
        var personal = GetRole();
        var budget = BudgetFor(personal);
        var points = system.GetPoints(_session);
        data.Number("points", Math.Max(0, points - budget.Spent)).Number("maxPoints", points)
            .String("balance", BankSystemExtensions.ToSpesoString(_profile.BankBalance));
        if (_jobRole?.Points is { } jobPoints)
            data.Number("jobPoints", jobPoints);

        if (hand)
        {
            if (_jobRole == null) return false;
            data.Array("handItems", CreateTguiHandChoices(_jobRole, personal, target));
        }
        else
        {
            AddRows(data, "personalItems", PersonalRows(personal, budget, slot));
            if (_jobRole != null)
                AddRows(data, "jobItems", JobRows(_jobRole, system, JobCost(_jobRole), slot, quick: true));
        }
        return true;
    }

    internal bool EquipPickerChoice(EntityUid preview, string target, bool hand, TguiActionData args)
    {
        if (_profile == null) return false;
        PrepareAccess(_profile);
        PrepareJobCatalog();
        _cachedTguiState = null;
        var system = _entities.System<PersonalLoadoutSystem>();
        var kind = args.String("kind");
        if (hand)
            return kind == "hand" && args.String("handKey") is { Length: > 0 } key &&
                EquipTguiHand(key, target);

        if (args.String("id") is not { Length: > 0 } id || PickerSlot(preview, target) is not { } slot)
            return false;
        if (kind == "job")
            return ToggleJob(id, args.String("group"), slot);
        if (kind != "personal") return false;
        var item = PersonalCatalogue().FirstOrDefault(candidate => candidate.ID == id);
        return item != null && FitsSlot(item, slot) && system.PersonalSlot(_profile, item, target) == target
            && TogglePersonal(item, slot);
    }
}
