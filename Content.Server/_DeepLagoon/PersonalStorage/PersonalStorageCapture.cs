using System.IO;
using System.Linq;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server.Database;
using Content.Shared.Mech.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Stacks;
using Robust.Shared.Audio.Components;
using Robust.Shared.EntitySerialization;
using Robust.Shared.IoC;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Markdown.Mapping;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.PersonalStorage;

/// <summary>
/// Action-driven entity graph capture using the native entity/component serializers. Advancing
/// this iterator never recursively serializes or deletes a whole subtree in one simulation step.
/// Its caller must hold the validated graph paused and inaccessible until durable commit/rollback.
/// </summary>
public sealed class PersonalStorageCapture(IEntityManager entities, IDependencyCollection dependencies)
{
    public static bool Forbidden(IEntityManager entities, EntityUid uid)
        => entities.Deleted(uid) || entities.IsQueuedForDeletion(uid) ||
           entities.HasComponent<ActorComponent>(uid) || entities.HasComponent<MobStateComponent>(uid) ||
           entities.HasComponent<Content.Server.Ghost.Roles.Components.GhostRoleComponent>(uid) ||
           entities.HasComponent<Content.Server.Salvage.ExpeditionSalvageComponent>(uid) ||
           entities.HasComponent<MapComponent>(uid) || entities.HasComponent<MapGridComponent>(uid) ||
           entities.HasComponent<PersonalStorageTerminalComponent>(uid) ||
           entities.HasComponent<Content.Server._DeepLagoon.Loadouts.CrimsonSunComponent>(uid) ||
           entities.TryGetComponent<MechComponent>(uid, out var mech) && mech.PilotSlot.ContainedEntity != null;

    /// <summary>One edge per step, including wide containers. Audio entities are runtime effects.</summary>
    public IEnumerable<bool> Discover(EntityUid root, List<EntityUid> result)
    {
        if (entities.Deleted(root) || !entities.TryGetComponent<TransformComponent>(root, out var rootTransform))
            throw new InvalidOperationException("storage_graph_changed");
        if (rootTransform.Anchored)
            throw new InvalidOperationException("storage_unanchor_first");
        var seen = new HashSet<EntityUid>();
        var pending = new Queue<EntityUid>(); pending.Enqueue(root);
        while (pending.TryDequeue(out var uid))
        {
            if (entities.HasComponent<AudioComponent>(uid)) continue;
            // Check before skipping unsavable effects: a save:false mob inside a crate must
            // never be silently omitted and then destroyed with its parent.
            if (Forbidden(entities, uid)) throw new InvalidOperationException("storage_invalid_item");
            if (entities.TryGetComponent<MetaDataComponent>(uid, out var metadata) && metadata.EntityPrototype?.MapSavable == false)
            {
                if (!entities.HasComponent<MechComponent>(uid))
                {
                    if (uid != root && (entities.HasComponent<Content.Shared.Actions.InstantActionComponent>(uid) ||
                        entities.HasComponent<Content.Shared.Actions.EntityTargetActionComponent>(uid) ||
                        entities.HasComponent<Content.Shared.Actions.WorldTargetActionComponent>(uid) ||
                        entities.HasComponent<Content.Shared.Actions.EntityWorldTargetActionComponent>(uid))) continue;
                    throw new InvalidOperationException("storage_invalid_item");
                }
            }
            if (!seen.Add(uid)) throw new InvalidOperationException("storage_graph_changed");
            if (seen.Count > PersonalStorageOperations.MaximumEntities || Forbidden(entities, uid))
                throw new InvalidOperationException("storage_invalid_item");
            if (uid == root && entities.GetComponent<MetaDataComponent>(uid).EntityPrototype == null)
                throw new InvalidOperationException("storage_invalid_item");
            result.Add(uid);
            yield return true;
            var transform = entities.GetComponent<TransformComponent>(uid);
            var childIds = new List<EntityUid>(transform.ChildCount);
            var children = transform.ChildEnumerator;
            while (children.MoveNext(out var child)) { childIds.Add(child); yield return true; }
            foreach (var child in childIds)
            {
                pending.Enqueue(child);
                yield return true;
            }
        }
    }

    public IEnumerable<bool> Capture(EntityUid root, IReadOnlyCollection<EntityUid> graph,
        Action<PersonalStorageSnapshot> complete, Guid request)
    {
        var inside = graph.ToHashSet();
        var serializer = new EntitySerializer(dependencies, new SerializationOptions
        {
            Category = FileCategory.Entity, MissingEntityBehaviour = MissingEntityBehaviour.Ignore, ErrorOnOrphan = false,
        });
        serializer.OnIsSerializeable += (Entity<MetaDataComponent> entity, ref bool serialize) => serialize &= inside.Contains(entity.Owner);
        serializer.SerializerProvider.RegisterSerializer(typeof(RecoveryDictionaryWriter<,>));
        // Reserve references before writing dictionaries keyed by another item in the same graph.
        foreach (var uid in graph)
        {
            serializer.GetYamlUid(uid);
            yield return true;
        }
        foreach (var uid in graph)
        {
            if (Forbidden(entities, uid)) throw new InvalidOperationException("storage_graph_changed");
#if DEEPLAGOON_ENGINE_INCREMENTAL_ENTITY_LOAD
            if (entities.HasComponent<MechComponent>(uid)) serializer.SerializeRuntimeEntity(uid, inside);
            else serializer.SerializeEntity(uid);
#else
            serializer.SerializeEntity(uid);
#endif
            if (serializer.ErroringEntities.Count != 0 || !serializer.EntityData.ContainsKey(serializer.GetYamlUid(uid)))
                throw new InvalidOperationException("storage_serialization_failed");
            yield return true;
        }
        if (serializer.EntityData.Count != graph.Count) throw new InvalidOperationException("storage_serialization_failed");
        // Build/YAML emission touches detached nodes only; the simulation thread does not format a 32 MiB document.
        var document = serializer.Write();
        var rootMeta = entities.GetComponent<MetaDataComponent>(root);
        var prototype = rootMeta.EntityPrototype?.ID ?? throw new InvalidOperationException("storage_invalid_item");
        var name = rootMeta.EntityName;
        var quantity = entities.TryGetComponent<StackComponent>(root, out var stack) ? stack.Count : 1;
        // Only inventory contents belong in the preview: skip machine parts, actions and effects.
        // Bound this metadata independently of the complete snapshot used to restore the object.
        var contents = new List<PersonalStoredContent>();
        var containers = entities.System<Robust.Shared.Containers.SharedContainerSystem>();
        foreach (var uid in graph)
        {
            if (uid != root && contents.Count < 100 &&
                entities.HasComponent<Content.Shared.Item.ItemComponent>(uid) &&
                containers.TryGetContainingContainer(uid, out var container) &&
                container.ID is not ("machine_parts" or "machine_board"))
            {
                var meta = entities.GetComponent<MetaDataComponent>(uid);
                contents.Add(new(meta.EntityPrototype?.ID ?? "", meta.EntityName,
                    entities.TryGetComponent<StackComponent>(uid, out var childStack) ? childStack.Count : 1));
            }
            yield return true;
        }
        var emit = System.Threading.Tasks.Task.Run(() =>
        {
            using var writer = new StringWriter();
            new YamlStream(new YamlDocument(document.ToYaml())).Save(new YamlMappingFix(new Emitter(writer)), false);
            var data = writer.ToString();
            if (data.Length > PersonalStorageOperations.MaximumSnapshotBytes) throw new InvalidOperationException("storage_snapshot_too_large");
            return new PersonalStorageSnapshot(new(request, prototype, name, quantity, graph.Count,
                PersonalStorageOperations.Hash(data), Contents: contents.ToArray()), data);
        });
        _ = emit.ContinueWith(t => { _ = t.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        while (!emit.IsCompleted) yield return true;
        complete(emit.GetAwaiter().GetResult());
    }
}

[RegisterComponent]
public sealed partial class PersonalStorageTerminalComponent : Component
{
    [DataField] public Guid StorageOwner;
    [DataField] public Guid Link;
    [DataField] public bool MagnetEnabled;
    public TimeSpan NextMagnet;
    public EntityUid? ScanGrid;
    public TransformChildrenEnumerator? Scan;
    public readonly Dictionary<EntityUid, TimeSpan> MagnetRejected = new();
}

[RegisterComponent]
public sealed partial class PersonalStorageTransporterComponent : Component
{
    [DataField] public Guid StorageOwner;
    [DataField] public Guid Link;
}

[RegisterComponent]
public sealed partial class PersonalStorageUpgradeComponent : Component
{
    [DataField] public Guid Link;
}

[RegisterComponent]
public sealed partial class PersonalStorageUpgradeBundleComponent : Component;

/// <summary>Explicit opt-in on wall cupboards and wall freezers, inherited by their variants.</summary>
[RegisterComponent]
public sealed partial class PersonalStorageUpgradeableComponent : Component;

/// <summary>Operation-local interaction fence; never serialized into the stored item.</summary>
[RegisterComponent, UnsavedComponent]
public sealed partial class PersonalStorageReservedComponent : Component;

[RegisterComponent]
public sealed partial class PersonalStoragePurchaseBundleComponent : Component;

[RegisterComponent]
public sealed partial class PersonalStorageVoucherComponent : Component
{
    [DataField] public Guid User;
    [DataField] public Guid Run;
    [DataField] public Guid Claim;
}
