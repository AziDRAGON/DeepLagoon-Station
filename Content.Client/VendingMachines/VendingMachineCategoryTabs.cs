using System.Linq;
using Content.Shared.VendingMachines;

namespace Content.Client.VendingMachines;

internal static class VendingMachineCategoryTabs
{
    public static IEnumerable<(int Id, string Name)> GetVisible(VendingMachineInventoryPrototype? pack, IEnumerable<int> visibleIds)
    {
        if (pack == null || pack.Categories.Count == 0)
            yield break;

        var visible = visibleIds.ToHashSet();
        for (var id = 0; id < pack.Categories.Count; id++)
        {
            var category = pack.Categories[id];
            if (!category.Restricted || visible.Contains(id))
                yield return (id, Loc.GetString(category.Name));
        }

        if (visible.Contains(int.MaxValue))
            yield return (int.MaxValue, Loc.GetString("dl-vending-other"));
    }
}
