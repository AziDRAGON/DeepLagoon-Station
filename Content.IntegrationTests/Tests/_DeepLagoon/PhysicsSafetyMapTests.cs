using System.Collections.Generic;
using Content.Shared.Physics;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Prototypes;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Events;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class PhysicsSafetyMapTests
{
    private sealed class RejectedFixtureListener : EntitySystem
    {
        public readonly List<string> Rejected = new();

        public override void Initialize()
        {
            SubscribeLocalEvent<InvalidPhysicsFixtureEvent>(OnRejected);
        }

        private void OnRejected(ref InvalidPhysicsFixtureEvent ev)
        {
            Rejected.Add($"{ev.Entity}: {ev.FixtureId}: {ev.Reason}");
        }
    }

    [Test]
    public async Task FormerImplicitFixtureShapesPreserveGeometryAndCollisionFlags()
    {
        await using var pair = await PoolManager.GetServerClient();
        var bounds = Box2.UnitCentered;
        var corners = new[] { bounds.BottomLeft, bounds.BottomRight, bounds.TopRight, bounds.TopLeft };

        void Check(IPrototypeManager manager, string id, bool hard, CollisionGroup layer, CollisionGroup mask)
        {
            var prototype = manager.Index<EntityPrototype>(id);
            Assert.That(prototype.Components.TryGetComponent("Fixtures", out var component), Is.True, id);
            var fixture = ((FixturesComponent)component!).Fixtures["fix1"];
            Assert.That(fixture.Shape, Is.TypeOf<PolygonShape>(), id);
            Assert.That(((PolygonShape) fixture.Shape).Vertices, Is.EquivalentTo(corners), id);
            Assert.That(fixture.Hard, Is.EqualTo(hard), id);
            Assert.That(fixture.CollisionLayer, Is.EqualTo((int) layer), id);
            Assert.That(fixture.CollisionMask, Is.EqualTo((int) mask), id);
        }

        void CheckPrototypes(IPrototypeManager manager)
        {
            Check(manager, "AirlockGlassShuttle", true, CollisionGroup.GlassAirlockLayer, CollisionGroup.None);
            Check(manager, "AirlockExternalGlassShuttleUSSPLocked", true, CollisionGroup.GlassAirlockLayer, CollisionGroup.None);
            Check(manager, "Crystallizer", true, CollisionGroup.MachineLayer, CollisionGroup.MachineMask);
            Check(manager, "DLApartmentElevatorPanel", false, CollisionGroup.None, CollisionGroup.None);
        }

        await pair.Server.WaitAssertion(() => CheckPrototypes(pair.Server.ResolveDependency<IPrototypeManager>()));
        await pair.Client.WaitAssertion(() => CheckPrototypes(pair.Client.ResolveDependency<IPrototypeManager>()));
        await pair.CleanReturnAsync();
    }

    [TestCase("/Maps/_Mono/Outpost/caelestinus_central.yml", false)]
    [TestCase("/Maps/_DeepLagoon/Apartments/apartment_hub.yml", true)]
    public async Task MapLoadsWithoutQuarantiningValidEntities(string path, bool isGrid)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var server = pair.Server;
        var entities = server.EntMan;
        await server.WaitAssertion(() =>
        {
            var rejected = entities.System<RejectedFixtureListener>().Rejected;
            rejected.Clear();
            var loader = entities.System<MapLoaderSystem>();
            if (isGrid)
            {
                entities.System<SharedMapSystem>().CreateMap(out var mapId);
                Assert.That(loader.TryLoadGrid(mapId, new ResPath(path), out var grid), Is.True);
                Assert.That(grid, Is.Not.Null);
            }
            else
            {
                Assert.That(loader.TryLoadMap(new ResPath(path), out var map, out var grids), Is.True);
                Assert.That(map, Is.Not.Null);
                Assert.That(grids, Is.Not.Empty);
            }
            Assert.That(rejected, Is.Empty, string.Join('\n', rejected));
        });
        await pair.CleanReturnAsync();
    }
}
