using Content.Shared.Actions;
using Content.Shared.Weapons.Ranged.Components;

namespace Content.Shared.Weapons.Ranged.Systems;

public sealed partial class ActionGunSystem : EntitySystem
{
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private SharedGunSystem _gun = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<ActionGunComponent, MapInitEvent>(OnMapInit);
        SubscribeLocalEvent<ActionGunComponent, ComponentShutdown>(OnShutdown);
        SubscribeLocalEvent<ActionGunComponent, ActionGunShootEvent>(OnShoot);
    }

    private void OnMapInit(Entity<ActionGunComponent> ent, ref MapInitEvent args)
    {
        if (string.IsNullOrEmpty(ent.Comp.Action))
            return;

        _actions.AddAction(ent, ref ent.Comp.ActionEntity, ent.Comp.Action);
        EnsureRuntimeEntity(ent.Comp);
    }

    // The action belongs to the owner, but its private implementation entity
    // lives in nullspace. A closed map snapshot can only store the former.
    public static ActionGunComponent SnapshotWithoutRuntimeEntity(ActionGunComponent source) => new()
    {
        Action = source.Action,
        ActionEntity = source.ActionEntity,
        GunProto = source.GunProto,
    };

    public void EnsureRuntimeEntity(ActionGunComponent component)
    {
        if (component.Gun == null && !string.IsNullOrEmpty(component.Action))
            component.Gun = Spawn(component.GunProto);
    }

    private void OnShutdown(Entity<ActionGunComponent> ent, ref ComponentShutdown args)
    {
        if (ent.Comp.Gun is {} gun)
            QueueDel(gun);
    }

    private void OnShoot(Entity<ActionGunComponent> ent, ref ActionGunShootEvent args)
    {
        if (TryComp<GunComponent>(ent.Comp.Gun, out var gun))
            _gun.AttemptShoot(ent, ent.Comp.Gun.Value, gun, args.Target);
    }
}

