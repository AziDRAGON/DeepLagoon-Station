using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Content.Server._WF.SafetyDepositBox;
using Content.Server.Database;
using Content.Shared._WF.SafetyDepositBox.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Moq;
using Robust.Shared.Asynchronous;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.UnitTesting;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class SafetyDepositBoxTests
{
    [TestPrototypes]
    private const string ItemPrototypes = """
        - type: entity
          parent: BaseItem
          id: DepositTestUnsavableItem
          save: false
        """;

    [Test]
    public async Task SerializationFailureLeavesTheOriginalBoxIntact()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var actor = entities.SpawnEntity("MobHumanDummy", map.GridCoords);
            var terminal = entities.SpawnEntity("SafetyDepositConsole", map.GridCoords);
            var console = entities.GetComponent<SafetyDepositConsoleComponent>(terminal);
            var box = entities.SpawnEntity("SafetyDepositBoxLarge", map.GridCoords);
            var storage = entities.GetComponent<StorageComponent>(box);
            var validItem = entities.SpawnEntity("Screwdriver", map.GridCoords);
            var unsavableItem = entities.SpawnEntity("DepositTestUnsavableItem", map.GridCoords);
            var storageSystem = entities.System<SharedStorageSystem>();
            var slotSystem = entities.System<ItemSlotsSystem>();
            var tasks = server.ResolveDependency<ITaskManager>();
            var database = server.ResolveDependency<IServerDbManager>();
            var owner = Guid.NewGuid();
            var record = Complete(tasks, database.PurchaseSafetyDepositBox(owner, 0, "Test owner", "SafetyDepositBoxLarge"));
            Assert.That(Complete(tasks, database.ClearSafetyDepositBoxItems(record.BoxId, 1)), Is.True);
            Assert.That(Complete(tasks, database.ClearSafetyDepositBoxItems(record.BoxId, 2)), Is.False);
            Assert.That(slotSystem.TryInsert(terminal, console.BoxSlot, box, user: null), Is.True);
            Assert.That(storageSystem.Insert(box, validItem, out _, storageComp: storage, playSound: false), Is.True);
            Assert.That(storageSystem.Insert(box, unsavableItem, out _, storageComp: storage, playSound: false), Is.True);

            var failureLevel = pair.ServerLogHandler.FailureLevel;
            try
            {
                pair.ServerLogHandler.FailureLevel = LogLevel.Fatal; // The serializer logs the intentional refusal.
                Complete(tasks, entities.System<SafetyDepositBoxSystem>()
                    .DepositBoxAsync(terminal, console, actor, box, record.BoxId, storage));
            }
            finally
            {
                pair.ServerLogHandler.FailureLevel = failureLevel;
            }

            var persisted = Complete(tasks, database.GetSafetyDepositBox(record.BoxId));
            Assert.Multiple(() =>
            {
                Assert.That(console.BoxSlot.Item, Is.EqualTo(box));
                Assert.That(storage.Container.ContainedEntities, Is.EquivalentTo(new[] { validItem, unsavableItem }));
                Assert.That(persisted!.LastWithdrawn, Is.Not.Null);
                Assert.That(persisted.LastWithdrawnRoundId, Is.EqualTo(1));
                Assert.That(persisted.Items, Is.Empty);
            });
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("legacy empty", true)]
    [TestCase("unreadable", false)]
    [TestCase("database declined", false)]
    public async Task WithdrawalPublishesOnlyWhenContentsAndDatabaseAreReady(string condition, bool issued)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var actor = entities.SpawnEntity("MobHumanDummy", map.GridCoords);
            var terminal = entities.SpawnEntity("SafetyDepositConsole", map.GridCoords);
            var console = entities.GetComponent<SafetyDepositConsoleComponent>(terminal);
            var tool = entities.SpawnEntity("Screwdriver", map.GridCoords);
            using var writer = new StringWriter();
            Assert.That(entities.System<MapLoaderSystem>().TrySaveEntity(tool, writer), Is.True);
            entities.DeleteEntity(tool);

            var box = new WayfarerSafetyDepositBox
            {
                BoxId = Guid.NewGuid(),
                OwnerUserId = Guid.NewGuid(),
                OwnerName = "Test owner",
                ProtoId = "SafetyDepositBoxLarge",
                Items = [new WayfarerSafetyDepositBoxItem { EntityData = writer.ToString() }],
            };
            if (condition == "legacy empty")
                box.Items.Add(new WayfarerSafetyDepositBoxItem { EntityData = "" });
            if (condition == "unreadable")
                box.Items.Add(new WayfarerSafetyDepositBoxItem { EntityData = "invalid: [" });

            var db = new Mock<IServerDbManager>();
            db.Setup(d => d.GetSafetyDepositBox(box.BoxId, It.IsAny<CancellationToken>())).ReturnsAsync(box);
            db.Setup(d => d.ClearSafetyDepositBoxItems(box.BoxId, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    var staged = entities.EntityQuery<SafetyDepositBoxComponent>(includePaused: true)
                        .Single(component => component.BoxId == box.BoxId);
                    Assert.That(entities.GetComponent<TransformComponent>(staged.Owner).MapID, Is.EqualTo(Robust.Shared.Map.MapId.Nullspace));
                    if (!issued)
                        return Task.FromResult(false);
                    box.Items.Clear();
                    box.LastWithdrawn = DateTime.UtcNow;
                    return Task.FromResult(true);
                });

            var system = entities.System<SafetyDepositBoxSystem>();
            var dependency = typeof(SafetyDepositBoxSystem).GetField("_dbManager", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var original = dependency.GetValue(system);
            var failureLevel = pair.ServerLogHandler.FailureLevel;
            try
            {
                dependency.SetValue(system, db.Object);
                if (condition == "unreadable")
                    pair.ServerLogHandler.FailureLevel = LogLevel.Fatal; // Expected snapshot parse failure.
                var tasks = server.ResolveDependency<ITaskManager>();
                Complete(tasks, system.WithdrawBoxAsync(terminal, console, actor, box.OwnerUserId, 0, box.BoxId));
                Complete(tasks, system.WithdrawBoxAsync(terminal, console, actor, box.OwnerUserId, 0, box.BoxId));
            }
            finally
            {
                dependency.SetValue(system, original);
                pair.ServerLogHandler.FailureLevel = failureLevel;
            }

            var boxes = entities.EntityQuery<SafetyDepositBoxComponent>(includePaused: true)
                .Where(component => component.BoxId == box.BoxId).ToArray();
            Assert.That(boxes, Has.Length.EqualTo(issued ? 1 : 0));
            var restored = entities.EntityQuery<SafetyDepositStoredComponent>(includePaused: true).ToArray();
            Assert.That(restored, Has.Length.EqualTo(issued ? 1 : 0));
            if (issued)
            {
                var storage = entities.GetComponent<StorageComponent>(boxes.Single().Owner);
                Assert.That(storage.Container.ContainedEntities, Is.EqualTo(new[] { restored.Single().Owner }));
            }

            Assert.That(box.LastWithdrawn.HasValue, Is.EqualTo(issued));
            Assert.That(box.Items, Has.Count.EqualTo(issued ? 0 : condition == "unreadable" ? 2 : 1));
            db.Verify(d => d.ClearSafetyDepositBoxItems(box.BoxId, It.IsAny<int>(), It.IsAny<CancellationToken>()),
                condition == "unreadable" ? Times.Never() : issued ? Times.Once() : Times.Exactly(2));
        });
        await pair.CleanReturnAsync();
    }

    private static void Complete(ITaskManager tasks, Task task)
    {
        tasks.BlockWaitOnTask(task);
        task.GetAwaiter().GetResult();
    }

    private static T Complete<T>(ITaskManager tasks, Task<T> task)
    {
        Complete(tasks, (Task) task);
        return task.GetAwaiter().GetResult();
    }
}
