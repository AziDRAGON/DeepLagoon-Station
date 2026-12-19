using Content.Shared.Containers.ItemSlots;
using Content.Shared.Mech.Components;
using Content.Shared.Stacks;
using Content.Shared.Wires;

namespace Content.Shared.Mech.EntitySystems;

public sealed class MechServiceSlotSystem : EntitySystem
{
    public override void Initialize()
    {
        SubscribeLocalEvent<MechUpgradesComponent, ItemSlotInsertAttemptEvent>(OnInsert);
        SubscribeLocalEvent<MechUpgradesComponent, ItemSlotEjectAttemptEvent>(OnEject);
    }

    private void OnInsert(Entity<MechUpgradesComponent> ent, ref ItemSlotInsertAttemptEvent args)
    {
        if (args.Slot.ContainerSlot?.ID is not
            (MechUpgradesComponent.CapacitorSlot or MechUpgradesComponent.ShieldSlot))
            return;

        if (args.User != null && !Comp<WiresPanelComponent>(ent).Open ||
            TryComp<StackComponent>(args.Item, out var stack) && stack.Count != 1)
            args.Cancelled = true;
    }

    private void OnEject(Entity<MechUpgradesComponent> ent, ref ItemSlotEjectAttemptEvent args)
    {
        if (args.User != null && args.Slot.ContainerSlot?.ID is MechUpgradesComponent.CapacitorSlot or
            MechUpgradesComponent.ShieldSlot &&
            !Comp<WiresPanelComponent>(ent).Open)
            args.Cancelled = true;
    }
}
