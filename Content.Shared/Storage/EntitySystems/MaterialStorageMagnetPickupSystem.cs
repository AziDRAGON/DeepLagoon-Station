using Content.Server.Storage.Components;
using Content.Shared.Materials;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Content.Shared.Examine;   // Frontier
using Content.Shared.Hands.Components;  // Frontier
using Content.Shared.Verbs;     // Frontier
using Robust.Shared.Utility;    // Frontier

namespace Content.Shared.Storage.EntitySystems;

/// <summary>
/// <see cref="MaterialStorageMagnetPickupComponent"/>
/// </summary>
public sealed partial class MaterialStorageMagnetPickupSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedMaterialStorageSystem _storage = default!;

    // Adapted from Lua-Frontier/Monolith-DS@a185868c2.
    [Dependency] private INetManager _net = default!;
    [Dependency] private IRobustRandom _random = default!;

    private static readonly TimeSpan ScanDelay = TimeSpan.FromSeconds(1);
    private const int MaxEntitiesToInsert = 15; // Mono

    private readonly HashSet<EntityUid> _nearby = new();
    private EntityQuery<MaterialComponent> _materialQuery;
    private EntityQuery<PhysicsComponent> _physicsQuery;

    public override void Initialize()
    {
        base.Initialize();
        _materialQuery = GetEntityQuery<MaterialComponent>();
        _physicsQuery = GetEntityQuery<PhysicsComponent>();
        SubscribeLocalEvent<MaterialStorageMagnetPickupComponent, MapInitEvent>(OnMagnetMapInit);
        SubscribeLocalEvent<MaterialStorageMagnetPickupComponent, ExaminedEvent>(OnExamined);  // Frontier
        SubscribeLocalEvent<MaterialStorageMagnetPickupComponent, GetVerbsEvent<AlternativeVerb>>(AddToggleMagnetVerb);    // Frontier
        SubscribeLocalEvent<MaterialStorageMagnetPickupComponent, GetVerbsEvent<InteractionVerb>>(AddIndustrialMagnetVerb);
    }


    private void OnMagnetMapInit(EntityUid uid, MaterialStorageMagnetPickupComponent component, MapInitEvent args)
    {
        if (_net.IsServer)
            component.NextScan = _timing.CurTime + ScanDelay * _random.NextFloat();
    }

    // Frontier, used to add the magnet toggle to the context menu
    private void AddToggleMagnetVerb(EntityUid uid, MaterialStorageMagnetPickupComponent component, GetVerbsEvent<AlternativeVerb> args)
    {
        if (HasComp<Content.Shared._DeepLagoon.Economy.IndustrialMachineControlsComponent>(uid)) return;
        if (!args.CanAccess || !args.CanInteract)
            return;

        if (!HasComp<HandsComponent>(args.User))
            return;

        AlternativeVerb verb = new()
        {
            Act = () =>
            {
                ToggleMagnet(uid, component);
            },
            Icon = new SpriteSpecifier.Texture(new("/Textures/Interface/VerbIcons/Spare/poweronoff.svg.192dpi.png")),
            Text = Loc.GetString(component.MagnetEnabled
               ? "magnet-pickup-component-disable-verb"
               : "magnet-pickup-component-enable-verb"),
            Priority = 3
        };

        args.Verbs.Add(verb);
    }

    private void AddIndustrialMagnetVerb(EntityUid uid, MaterialStorageMagnetPickupComponent component, GetVerbsEvent<InteractionVerb> args)
    {
        if (!HasComp<Content.Shared._DeepLagoon.Economy.IndustrialMachineControlsComponent>(uid) ||
            !args.CanAccess || !args.CanInteract || !HasComp<HandsComponent>(args.User)) return;
        args.Verbs.Add(new InteractionVerb
        {
            Text = Loc.GetString(component.MagnetEnabled ? "magnet-pickup-component-disable-verb" : "magnet-pickup-component-enable-verb"),
            Act = () => ToggleMagnet(uid, component),
        });
    }

    // Frontier, used to show the magnet state on examination
    private void OnExamined(EntityUid uid, MaterialStorageMagnetPickupComponent component, ExaminedEvent args)
    {
        args.PushMarkup(Loc.GetString("magnet-pickup-component-on-examine-main",
                        ("stateText", Loc.GetString(component.MagnetEnabled
                        ? "magnet-pickup-component-magnet-on"
                        : "magnet-pickup-component-magnet-off"))));
    }

    // Frontier, used to toggle the magnet on the ore bag/box
    public bool ToggleMagnet(EntityUid uid, MaterialStorageMagnetPickupComponent comp)
    {
        comp.MagnetEnabled = !comp.MagnetEnabled;
        if (comp.MagnetEnabled)
            comp.NextScan = _timing.CurTime;

        return comp.MagnetEnabled;
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (_net.IsClient)
            return;

        var query = EntityQueryEnumerator<MaterialStorageMagnetPickupComponent, MaterialStorageComponent, TransformComponent>();
        var currentTime = _timing.CurTime;

        while (query.MoveNext(out var uid, out var comp, out var storage, out var xform))
        {
            if (comp.NextScan > currentTime) // Reversed - Mono
                continue;

            comp.NextScan = currentTime + ScanDelay; // Mono: no need to rerun if built late in-round

            // Frontier - magnet disabled
            if (!comp.MagnetEnabled)
                continue;

            var parentUid = xform.ParentUid;
            var count = 0; // Mono

            _nearby.Clear();
            // Typed lookups can reject overlapping fixtures by their center when few materials exist.
            _lookup.GetEntitiesInRange(uid, comp.Range, _nearby, LookupFlags.Dynamic | LookupFlags.Sundries);
            foreach (var near in _nearby)
            {
                if (count >= MaxEntitiesToInsert) // Mono
                    break;

                if (near == parentUid || !_materialQuery.TryGetComponent(near, out var material))
                    continue;

                if (!_physicsQuery.TryGetComponent(near, out var physics) || physics.BodyStatus != BodyStatus.OnGround)
                    continue;

                if (comp.RestrictToMiningAndOwnGrid && !_storage.CanMagnetCollect(xform, Transform(near)))
                    continue;

                if (!_storage.TryInsertMaterialEntity(uid, near, uid, storage, material))
                    continue;

                count++; // Mono
            }

            if (count == 0 && comp.IdleScanDelay > ScanDelay)
                comp.NextScan = currentTime + comp.IdleScanDelay;
        }
    }
}
