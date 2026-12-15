using Content.Shared.Storage;
using Robust.Shared.EntitySerialization;
using Robust.Shared.IoC;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Generic;
using Robust.Shared.Serialization.TypeSerializers.Interfaces;

namespace Content.Server._DeepLagoon.Apartments;

/// <summary>Writes the positions of items belonging to a storage container in an apartment snapshot.</summary>
internal sealed class ApartmentStorageSnapshotWriter : ITypeWriter<Dictionary<EntityUid, ItemStorageLocation>>
{
    public static readonly ApartmentStorageSnapshotWriter Instance = new();
    private static readonly DictionarySerializer<EntityUid, ItemStorageLocation> NativeWriter = new();

    private ApartmentStorageSnapshotWriter() { }

    public DataNode Write(ISerializationManager manager, Dictionary<EntityUid, ItemStorageLocation> value,
        IDependencyCollection dependencies, bool alwaysWrite = false, ISerializationContext? context = null)
    {
        if (value.Count != 0 && context is EntitySerializer serializer && !serializer.WritingReadingPrototypes &&
            serializer.CurrentComponent == "Storage" && serializer.CurrentEntity is { } entity &&
            serializer.EntMan.TryGetComponent<StorageComponent>(entity.Owner, out var storage) &&
            ReferenceEquals(storage.StoredItems, value) && storage.Container is { } container)
        {
            var contained = new HashSet<EntityUid>(container.ContainedEntities);
            Dictionary<EntityUid, ItemStorageLocation>? filtered = null;
            foreach (var item in value.Keys)
            {
                var inContainer = contained.Contains(item);
                var parented = serializer.EntMan.TryGetComponent<TransformComponent>(item, out var transform) &&
                               transform.ParentUid == entity.Owner;
                var inSnapshot = serializer.YamlUidMap.ContainsKey(item);
                if (inContainer && parented && inSnapshot)
                    continue;

                // A stale position can refer to an item on another grid or in another container.
                // Temporary kit is excluded by the apartment capture. An ordinary item in the kit
                // must be staged by the return flow before we can safely commit the snapshot.
                var stale = !inContainer && !parented;
                var omittedKit = inContainer && parented && IsTemporaryKit(item, serializer.EntMan);
                if (!stale && !omittedKit)
                    throw new InvalidOperationException($"Apartment storage {entity.Owner} cannot save item {item}: " +
                        $"in container={inContainer}, parented={parented}, in snapshot={inSnapshot}.");

                filtered ??= new Dictionary<EntityUid, ItemStorageLocation>(value, value.Comparer);
                filtered.Remove(item);
            }

            // Multiple missing entity references would otherwise become the same YAML key, "invalid".
            value = filtered ?? value;
        }

        return NativeWriter.Write(manager, value, dependencies, alwaysWrite, context);
    }

    private static bool IsTemporaryKit(EntityUid item, IEntityManager entities)
    {
        if (!entities.HasComponent<ApartmentChameleonGearComponent>(item) ||
            !entities.TryGetComponent<TransformComponent>(item, out var transform))
            return false;

        var children = transform.ChildEnumerator;
        while (children.MoveNext(out var child))
            if (!IsTemporaryKit(child, entities))
                return false;

        return true;
    }
}
