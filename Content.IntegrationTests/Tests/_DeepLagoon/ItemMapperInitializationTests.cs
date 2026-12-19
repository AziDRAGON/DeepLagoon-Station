using Content.Shared.Containers.ItemSlots;
using Content.Shared.Storage.Components;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ItemMapperInitializationTests
{
    [TestPrototypes]
    private const string Prototypes = @"
- type: entity
  id: DLMapperWithoutContainers
  components:
  - type: Appearance
  - type: ItemMapper
    mapLayers:
      empty:
        whitelist: {}
        minCount: 0
        maxCount: 0
";

    [Test]
    public async Task EmptyMapperAndAtvBagFollowContainerInitializationAndChanges()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var appearance = entities.System<SharedAppearanceSystem>();
            var slots = entities.System<ItemSlotsSystem>();
            var pos = new EntityCoordinates(map.MapUid, 5, 5);

            void AssertLayers(EntityUid uid, params string[] layers)
            {
                Assert.That(appearance.TryGetData<ShowLayerData>(uid, StorageMapVisuals.LayerChanged, out var data), Is.True);
                Assert.That(data!.QueuedEntities, Is.EquivalentTo(layers));
            }

            var empty = entities.SpawnEntity("DLMapperWithoutContainers", pos);
            Assert.That(entities.HasComponent<ContainerManagerComponent>(empty), Is.False);
            AssertLayers(empty, "empty");

            var atv = entities.SpawnEntity("VehicleATVNF", pos);
            AssertLayers(atv);
            var bag = entities.SpawnEntity("ClothingBackpack", pos);
            Assert.That(slots.TryInsert(atv, "bag", bag, null), Is.True);
            AssertLayers(atv, "bag");
            Assert.That(slots.TryEject(atv, "bag", null, out var returned), Is.True);
            Assert.That(returned, Is.EqualTo(bag));
            AssertLayers(atv);
            entities.DeleteEntity(empty);
            entities.DeleteEntity(atv);
            entities.DeleteEntity(bag);
        });
        await pair.CleanReturnAsync();
    }
}
