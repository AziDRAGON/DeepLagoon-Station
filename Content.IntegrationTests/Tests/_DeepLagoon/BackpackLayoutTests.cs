using System.Collections.Generic;
using System.Linq;
using Content.Client.UserInterface.Systems.Storage.Controls;
using Content.Shared.Eye;
using Content.Shared.Item;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Client.UserInterface;
using Robust.Server.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class BackpackLayoutTests
{
    [Test]
    public async Task ReenteringItemsKeepManualLayout()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var (server, client) = pair;
        var map = await pair.CreateTestMap();
        NetEntity bag = default;
        var expected = new Dictionary<NetEntity, ItemStorageLocation>();
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            server.CfgMan.SetCVar(Robust.Shared.CVars.NetPVS, true);
            server.PlayerMan.SetAttachedEntity(server.PlayerMan.Sessions.Single(), em.SpawnEntity("MobHuman", map.GridCoords));
            var uid = em.SpawnEntity("ClothingBackpack", map.GridCoords);
            bag = em.GetNetEntity(uid);
            var storage = em.GetComponent<StorageComponent>(uid);
            storage.Grid = [new Box2i(0, 0, 5, 3)];

            void Add(int width, int height, int x, int y, int angle = 0)
            {
                var item = em.SpawnEntity("Pen", map.GridCoords);
                em.System<SharedItemSystem>().SetShape(item, [new Box2i(0, 0, width - 1, height - 1)]);
                var location = new ItemStorageLocation(Angle.FromDegrees(angle), (x, y));
                Assert.That(em.System<SharedStorageSystem>().InsertAt(uid, item, location, out _, playSound: false), Is.True);
                expected.Add(em.GetNetEntity(item), location);
            }

            // First-fit placement of the small pieces would block the only remaining 4x4 space.
            Add(1, 2, 4, 2, 90);
            Add(2, 2, 4, 0);
            Add(1, 2, 4, 3, 90);
            Add(4, 4, 0, 0);
        });
        await pair.RunTicksSync(10);

        StorageWindow window = null;
        var visible = expected.Keys.ToHashSet();

        void Check()
        {
            var em = client.EntMan;
            var uid = em.GetEntity(bag);
            var storage = em.GetComponent<StorageComponent>(uid);
            if (window == null)
            {
                window = new StorageWindow();
                window.UpdateContainer((uid, storage));
            }

            window.BuildItemPieces();
            var pieces = Pieces(window).ToDictionary(p => em.GetNetEntity(p.Entity), p => p.Location);
            var slots = storage.StoredItems.ToDictionary(p => em.GetNetEntity(p.Key), p => p.Value);
            var contents = storage.Container.ContainedEntities.Select(e => em.GetNetEntity(e)).ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(contents, Is.EquivalentTo(visible));
                Assert.That(slots, Is.EquivalentTo(expected));
                Assert.That(pieces, Is.EquivalentTo(expected.Where(p => visible.Contains(p.Key))));
            });
        }

        await client.WaitAssertion(Check);
        // Only the items leave visibility. The backpack itself gets no new layout.
        var vis = server.System<VisibilitySystem>();
        await server.WaitPost(() =>
        {
            foreach (var item in expected.Keys)
                vis.AddLayer(server.EntMan.GetEntity(item), (int) VisibilityFlags.Ghost);
        });
        await pair.RunTicksSync(10);
        visible.Clear();
        await client.WaitAssertion(Check);

        foreach (var item in expected.Keys)
        {
            await server.WaitPost(() => vis.RemoveLayer(server.EntMan.GetEntity(item), (int) VisibilityFlags.Ghost));
            await pair.RunTicksSync(5);
            visible.Add(item);
            await client.WaitAssertion(Check);
        }

        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var storage = em.GetComponent<StorageComponent>(em.GetEntity(bag));
            Assert.That(storage.Container.ContainedEntities.Select(e => em.GetNetEntity(e)), Is.EquivalentTo(expected.Keys));
            Assert.That(storage.StoredItems.ToDictionary(p => em.GetNetEntity(p.Key), p => p.Value), Is.EquivalentTo(expected));
        });
        await pair.CleanReturnAsync();
    }

    private static IEnumerable<ItemGridPiece> Pieces(Control parent)
    {
        foreach (var child in parent.Children)
        {
            if (child is ItemGridPiece piece)
                yield return piece;
            foreach (var nested in Pieces(child))
                yield return nested;
        }
    }
}
