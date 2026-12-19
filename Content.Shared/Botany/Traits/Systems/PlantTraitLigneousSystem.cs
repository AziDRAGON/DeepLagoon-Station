using Content.Shared.Botany.Events;
using Content.Shared.Botany.Systems;
using Content.Shared.Botany.Traits.Components;
using Content.Shared.Popups;
using Content.Shared.Tag;
using Content.Shared.Tools.Systems;
using Robust.Shared.Prototypes;

namespace Content.Shared.Botany.Traits.Systems;

/// <inheritdoc cref="PlantTraitLigneousComponent"/>
public sealed partial class PlantTraitLigneousSystem : EntitySystem
{
    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PlantTraitLigneousComponent, PlantHarvestAttemptEvent>(OnHarvestAttempt, before: [typeof(PlantHarvestSystem)]);
    }

    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private SharedToolSystem _tool = default!;
    [Dependency] private TagSystem _tags = default!;

    private static readonly ProtoId<TagPrototype> Hatchet = "BotanyHatchet";

    public bool CanHarvest(PlantTraitLigneousComponent trait, EntityUid tool)
    {
        return _tool.HasQuality(tool, trait.HarvestToolQuality)
            || trait.HarvestToolQuality.Id == "Sawing" && _tags.HasTag(tool, Hatchet);
    }

    private void OnHarvestAttempt(Entity<PlantTraitLigneousComponent> ent, ref PlantHarvestAttemptEvent args)
    {
        if (args.Cancelled || args.Used is { } used && CanHarvest(ent.Comp, used))
            return;

        _popup.PopupPredictedCursor(Loc.GetString("plant-component-ligneous-cant-harvest-message"), args.User);
        args.Cancelled = true;
    }
}
