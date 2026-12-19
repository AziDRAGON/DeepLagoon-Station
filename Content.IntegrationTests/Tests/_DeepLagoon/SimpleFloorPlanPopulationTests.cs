using Content.Server.Worldgen.Components.Debris;
using Content.Server.Worldgen.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class SimpleFloorPlanPopulationTests
{
    [TestPrototypes]
    private const string Prototypes = """
        - type: entity
          id: DLTestFloorPlanPopulator
          components:
          - type: SimpleFloorPlanPopulator
            entries:
              Plating:
              - id: SheetSteel1
        """;

    [Test]
    public async Task SpawnCallbackCanAddAChunkDuringPopulation()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var home = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var grid = em.GetComponent<MapGridComponent>(home.Grid);
            var tile = home.Tile.Tile;
            maps.SetTile(home.Grid, grid, new Vector2i(16, 0), tile);
            var prototypeManager = pair.Server.ResolveDependency<IPrototypeManager>();
            EntProtoId fixture = "DLTestFloorPlanPopulator";
            var prototypeEntity = prototypeManager.Index(fixture);
            em.AddComponents(home.Grid, prototypeEntity, removeExisting: false);
            Assert.That(em.HasComponent<SimpleFloorPlanPopulatorComponent>(home.Grid), Is.True);
            const string prototype = "SheetSteel1";
            var spawned = 0;
            void OnInitialized(Entity<MetaDataComponent> entity)
            {
                if (entity.Comp.EntityPrototype?.ID != prototype)
                    return;
                if (++spawned == 1)
                    maps.SetTile(home.Grid, grid, new Vector2i(64, 0), tile);
            }

            em.EntityInitialized += OnInitialized;
            try
            {
                em.EventBus.RaiseLocalEvent(home.Grid, new LocalStructureLoadedEvent());
                Assert.That(spawned, Is.EqualTo(2), "Each eligible original tile is populated even when spawning adds another map chunk.");
            }
            finally
            {
                em.EntityInitialized -= OnInitialized;
            }
        });
        await pair.CleanReturnAsync();
    }
}
