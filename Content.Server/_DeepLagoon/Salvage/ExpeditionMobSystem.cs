using System.Linq;
using Content.Server.Body.Systems;
using Content.Server.Construction;
using Content.Server.Salvage;
using Content.Shared.Body.Components;
using Content.Shared.Chemistry.Components;
using Content.Shared.Cloning;
using Content.Shared.Gibbing.Components;
using Content.Shared.Gibbing.Events;
using Content.Shared.Gibbing.Systems;
using Content.Shared.NPC.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using static Content.Shared.Species.ReformSystem;

namespace Content.Server._DeepLagoon.Salvage;

/// <summary>Gibs expedition-born mobs when they leave, including inside moving grids and containers.</summary>
public sealed partial class ExpeditionMobSystem : EntitySystem
{
    [Dependency] private BodySystem _body = default!;
    [Dependency] private GibbingSystem _gibbing = default!;
    [Dependency] private MetaDataSystem _meta = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    private readonly HashSet<EntityUid> _pending = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ExpeditionSalvageComponent, ConstructionChangeEntityEvent>(OnConstruction);
        SubscribeLocalEvent<ExpeditionSalvageComponent, CloningEvent>(OnClone);
        SubscribeLocalEvent<ExpeditionMobComponent, GotRehydratedEvent>(OnRehydrated);
        SubscribeLocalEvent<ReformSpawnEvent>(OnReform);
        SubscribeLocalEvent<ExpeditionMobComponent, ComponentInit>(OnInit);
        SubscribeLocalEvent<ExpeditionMobComponent, ComponentRemove>(OnRemove);
        SubscribeLocalEvent<ExpeditionMobComponent, MetaFlagRemoveAttemptEvent>(OnMetaFlagRemoveAttempt);
        SubscribeLocalEvent<ExpeditionMobComponent, MapUidChangedEvent>(OnMapChanged);
    }

    private void OnConstruction(EntityUid uid, ExpeditionSalvageComponent component, ConstructionChangeEntityEvent args)
    {
        // The same event is sent to both entities before the new one starts.
        if (uid == args.Old)
            Inherit(args.Old, args.New);
    }

    private void OnClone(Entity<ExpeditionSalvageComponent> ent, ref CloningEvent args)
        => Inherit(ent, args.Target);

    private void OnRehydrated(Entity<ExpeditionMobComponent> ent, ref GotRehydratedEvent args)
        => Inherit(ent, args.Target);

    // Construction hands us an uninitialized entity. Cloning and hydration hand us a complete body.
    public void Inherit(EntityUid source, EntityUid target)
    {
        if (TryComp<ExpeditionMobComponent>(source, out var native))
        {
            EntityManager.System<ExpeditionLootSystem>().MarkFaunaSource(target, native.Expedition);
            if (!HasComp<ExpeditionMobComponent>(target))
            {
                AddComp(target, new ExpeditionMobComponent { Expedition = native.Expedition });
                // Rehydration and cloning can supply origin after the NPC's MapInit has already run.
                if (MetaData(target).EntityLifeStage == EntityLifeStage.MapInitialized &&
                    TryComp<NpcFactionMemberComponent>(target, out var faction))
                    EntityManager.System<SalvageExpeditionHostilitySystem>().AssignHostility((target, faction));
            }
        }
        else if (HasComp<ExpeditionSalvageComponent>(source))
        {
            EntityManager.System<ExpeditionSalvageSystem>().ProtectDefender(target);
        }
    }

    private void OnReform(ref ReformSpawnEvent ev) => ev.Overrides = Replacement(ev.Source);

    // Keep the original expedition even across intermediate non-mob forms and off-map replacements.
    public ComponentRegistry? Replacement(EntityUid source)
    {
        if (TryComp<ExpeditionMobComponent>(source, out var native))
        {
            var components = new ComponentRegistry
            {
                [Factory.GetComponentName<ExpeditionMobComponent>()] = new(new ExpeditionMobComponent { Expedition = native.Expedition }),
            };
            // A replacement may itself be a spawner or a parent, even aboard a shuttle.
            if (TryComp<ExpeditionLootOriginComponent>(source, out var origin))
                components[Factory.GetComponentName<ExpeditionLootOriginComponent>()] = new(origin);
            return components;
        }

        if (HasComp<ExpeditionSalvageComponent>(source))
            return new ComponentRegistry
            {
                [Factory.GetComponentName<ExpeditionSalvageComponent>()] = new(new ExpeditionSalvageComponent()),
            };

        return null;
    }

    private void OnInit(Entity<ExpeditionMobComponent> ent, ref ComponentInit args)
    {
        _meta.AddFlag(ent, MetaDataFlags.ExtraTransformEvents);
        // Older snapshots stored the mob's expedition before loot origins had a fauna flag.
        // Never infer this from terrain or from a loot stamp alone.
        if (!TryComp<ExpeditionLootOriginComponent>(ent, out var origin))
            EntityManager.System<ExpeditionLootSystem>().MarkFaunaSource(ent, ent.Comp.Expedition);
        else if (origin.Expedition == ent.Comp.Expedition)
            origin.FaunaSource = true;

        // Replacements can already be outside their original map.
        if (Transform(ent).MapUid != ent.Comp.Expedition)
            _pending.Add(ent);
    }

    private void OnRemove(Entity<ExpeditionMobComponent> ent, ref ComponentRemove args)
    {
        _pending.Remove(ent);
        _meta.RemoveFlag(ent, MetaDataFlags.ExtraTransformEvents);
    }

    private void OnMetaFlagRemoveAttempt(Entity<ExpeditionMobComponent> ent, ref MetaFlagRemoveAttemptEvent args)
    {
        if (ent.Comp.LifeStage <= ComponentLifeStage.Running)
            args.ToRemove &= ~MetaDataFlags.ExtraTransformEvents;
    }

    private void OnMapChanged(Entity<ExpeditionMobComponent> ent, ref MapUidChangedEvent args)
    {
        // Transform events also reach children of moving grids/containers. Gibbing here would
        // modify the transform hierarchy while the original move is still being processed.
        _pending.Add(ent);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        if (_pending.Count == 0)
            return;

        var pending = _pending.ToArray();
        _pending.Clear();
        foreach (var uid in pending)
        {
            if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) ||
                !TryComp<ExpeditionMobComponent>(uid, out var origin) ||
                Transform(uid).MapUid == origin.Expedition)
                continue;

            if (Transform(uid).MapUid != null)
            {
                if (TryComp<BodyComponent>(uid, out var body))
                    _body.GibBody(uid, gibOrgans: true, body: body);
                else
                {
                    // Bodyless NPCs also contain action and solution entities. Drop their
                    // physical contents, keeping those internal entities attached for deletion.
                    if (TryComp<ContainerManagerComponent>(uid, out var manager))
                    {
                        foreach (var container in _containers.GetAllContainers(uid, manager))
                        {
                            foreach (var child in container.ContainedEntities.ToArray())
                            {
                                if (HasComp<PhysicsComponent>(child))
                                    _transform.DropNextTo(child, (uid, Transform(uid)));
                            }
                        }
                    }

                    _gibbing.TryGibEntity(uid, (uid, EnsureComp<GibbableComponent>(uid)),
                        GibType.Gib, GibContentsOption.Skip, out _, launchGibs: false);
                }
            }

            // Also handles bodies moved into nullspace, where gib effects cannot be spawned.
            QueueDel(uid);
        }
    }
}
