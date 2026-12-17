using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Content.Server._DeepLagoon.Apartments;
using Content.Server.Kitchen.Components;
using Content.Server.Kitchen.EntitySystems;
using Content.Server.Nyanotrasen.Kitchen.Components;
using Content.Server.Nyanotrasen.Kitchen.EntitySystems;
using Content.Server.Power.Components;
using Content.Server.Temperature.Components;
using Content.Server.Temperature.Systems;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared._NF.Kitchen.Components;
using Content.Shared.Botany.Components;
using Content.Shared.Botany.Events;
using Content.Shared.Botany.Items.Components;
using Content.Shared.Botany.Systems;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Kitchen;
using Content.Shared.Kitchen.Components;
using Content.Shared.Placeable;
using Content.Shared.Temperature;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ApartmentHouseholdTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static EntityUid Place(ApartmentSystem system, ApartmentSystem.Instance room, string model, int x, int y,
        string id = null)
    {
        var placement = new ApartmentPlacement { Id = id ?? model, Furniture = "DLAptUtility" + model, X = x, Y = y };
        var uid = (EntityUid)typeof(ApartmentSystem).GetMethod("SpawnFurniture", Private)!
            .Invoke(system, new object[] { placement, room.Grid, true })!;
        room.Furniture.Add(placement.Id, uid);
        return uid;
    }

    [Test]
    public async Task ApartmentCropsGrowAndRemainHarvestableAfterReload()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        var crops = new[]
        {
            ("LilySeeds", "FoodLily", 1, 2),
            ("PoppySeeds", "FoodPoppy", 2, 2),
            ("TeaPlantSeeds", "LeavesTea", 3, 1),
            ("LemonSeeds", "FoodLemon", 5, 2),
            ("TomatoSeeds", "FoodTomato", 6, 2),
        };
        var growing = new List<EntityUid>();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var entities = pair.Server.EntMan;
            var system = entities.System<ApartmentSystem>();
            var session = pair.Server.PlayerMan.Sessions.Single();
            typeof(ApartmentSystem).GetMethod("OpenLobbyEditor", Private)!.Invoke(system, new object[] { session });
            var room = system.Instances[session.UserId];
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var trays = entities.System<PlantTraySystem>();
            var solutions = entities.System<SharedSolutionContainerSystem>();
            var user = entities.SpawnEntity(null, new EntityCoordinates(room.Grid, 2.5f, 1.5f));
            foreach (var (seed, _, x, y) in crops)
            {
                var tray = Place(system, room, "hydroponicsTray", x, y, seed);
                var state = entities.GetComponent<PlantTrayComponent>(tray);
                trays.AdjustWater(tray, -25);
                var before = state.WaterLevel;
                Assert.That(solutions.TryGetSolution(tray, state.SoilSolutionName, out var soil, out _), Is.True);
                Assert.That(solutions.TryAddReagent(soil!.Value, "Water", 5), Is.True);
                trays.UpdateReagents(tray);
                Assert.That(state.WaterLevel, Is.GreaterThan(before));

                var item = prototypes.Index<ApartmentItemPrototype>("DLApartment" + seed);
                var packet = entities.SpawnEntity(item.Entity, new EntityCoordinates(room.Grid, Vector2.One));
                var attempt = new PlantingSeedAttemptEvent((packet, entities.GetComponent<SeedComponent>(packet)), user);
                entities.EventBus.RaiseLocalEvent(tray, ref attempt);
                Assert.That(trays.TryGetPlant(tray, out var planted), Is.True, seed);
                Assert.That(entities.GetComponent<TransformComponent>(planted!.Value).ParentUid, Is.EqualTo(tray));
                entities.DeleteEntity(packet);
                growing.Add(planted.Value);
            }
            entities.DeleteEntity(user);
        });

        // The growth roll is seeded by the plant and the current game tick.
        for (var cycle = 0; cycle < 40 && growing.Count > 0; cycle++)
        {
            await pair.RunTicksSync(1);
            await pair.Server.WaitAssertion(() =>
            {
                var entities = pair.Server.EntMan;
                var plants = entities.System<PlantSystem>();
                foreach (var plant in growing)
                    plants.UpdatePlant(plant, force: true);
                growing.RemoveAll(plant => entities.GetComponent<PlantHolderComponent>(plant).ReadyForHarvest);
            });
        }

        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var system = entities.System<ApartmentSystem>();
            var owner = pair.Server.PlayerMan.Sessions.Single().UserId;
            var room = system.Instances[owner];
            var trays = entities.System<PlantTraySystem>();
            var harvest = entities.System<PlantHarvestSystem>();
            var saved = new Dictionary<string, (int Age, float Water, float Nutrients)>();
            foreach (var (seed, _, _, _) in crops)
            {
                var tray = room.Furniture[seed];
                var state = entities.GetComponent<PlantTrayComponent>(tray);
                Assert.That(trays.TryGetPlant(tray, out var planted), Is.True, seed);
                var holder = entities.GetComponent<PlantHolderComponent>(planted!.Value);
                Assert.That(holder.ReadyForHarvest, Is.True, $"{seed} age {holder.Age}, health {holder.Health}");
                saved.Add(seed, (holder.Age, state.WaterLevel, state.NutritionLevel));
            }

            Assert.That(system.SaveApartment(room), Is.True);
            typeof(ApartmentSystem).GetMethod("Cleanup", Private)!.Invoke(system, null);
            room = system.PrepareElevatorApartment(owner);
            var user = entities.SpawnEntity(null, new EntityCoordinates(room.Grid, 2.5f, 1.5f));
            foreach (var (seed, product, _, _) in crops)
            {
                var tray = room.Furniture[seed];
                var state = entities.GetComponent<PlantTrayComponent>(tray);
                Assert.That(state.WaterLevel, Is.EqualTo(saved[seed].Water), seed);
                Assert.That(state.NutritionLevel, Is.EqualTo(saved[seed].Nutrients), seed);
                Assert.That(trays.TryGetPlant(tray, out var plant), Is.True, seed);
                var holder = entities.GetComponent<PlantHolderComponent>(plant!.Value);
                Assert.That(holder.Age, Is.EqualTo(saved[seed].Age), seed);
                Assert.That(holder.ReadyForHarvest, Is.True, seed);
                Assert.That(harvest.TryHandleHarvest(plant.Value, user), Is.True, seed);
                Assert.That(entities.EntityQuery<MetaDataComponent, TransformComponent>(true)
                    .Any(p => p.Item2.GridUid == room.Grid && p.Item1.EntityPrototype?.ID == product), Is.True, product);
                Assert.That(harvest.TryHandleHarvest(plant.Value, user), Is.False, seed);
            }
            entities.DeleteEntity(user);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SelfPoweredApartmentKitchenCooksHeatsAndJuices(bool reload)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true, InLobby = true });
        var foodOnHeaters = new Dictionary<string, EntityUid>();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            var session = pair.Server.PlayerMan.Sessions.Single();
            var system = pair.Server.EntMan.System<ApartmentSystem>();
            typeof(ApartmentSystem).GetMethod("OpenLobbyEditor", Private)!.Invoke(system, new object[] { session });
            var room = system.Instances[session.UserId];
            Place(system, room, "KitchenElectricRange", 2, 3);
            Place(system, room, "KitchenElectricGrill", 5, 3);
            Place(system, room, "KitchenMicrowave", 1, 2);
            Place(system, room, "KitchenAssembler", 2, 2);
            Place(system, room, "KitchenReagentGrinder", 5, 2);
            Place(system, room, "KitchenDeepFryer", 6, 2);
            foreach (var key in new[] { "KitchenElectricRange", "KitchenElectricGrill" })
            {
                var location = pair.Server.EntMan.GetComponent<TransformComponent>(room.Furniture[key]).Coordinates;
                // The range's burners occupy the back of the tile, above the oven door.
                var surface = location.Offset(new Vector2(0, key == "KitchenElectricRange" ? 0.3f : 0.1f));
                foodOnHeaters.Add(key, pair.Server.EntMan.SpawnEntity("FoodMeat", surface));
            }
        });
        await pair.RunTicksSync(15);
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var system = entities.System<ApartmentSystem>();
            var room = system.Instances[pair.Server.PlayerMan.Sessions.Single().UserId];
            var containers = entities.System<SharedContainerSystem>();
            var coords = new EntityCoordinates(room.Grid, Vector2.One);
            foreach (var (key, uid) in room.Furniture.Where(p => p.Key.StartsWith("Kitchen")))
            {
                var receiver = entities.GetComponent<ApcPowerReceiverComponent>(uid);
                Assert.That(receiver.NeedsPower, Is.False, key);
                Assert.That(receiver.Powered, Is.True, key);
            }

            void Cook(string key, uint seconds, string result, params string[] ingredients)
            {
                var uid = room.Furniture[key];
                var appliance = entities.GetComponent<MicrowaveComponent>(uid);
                foreach (var ingredient in ingredients)
                    Assert.That(containers.Insert(entities.SpawnEntity(ingredient, coords), appliance.Storage), Is.True, ingredient);
                if (reload && key == "KitchenMicrowave")
                {
                    typeof(ApartmentSystem).GetMethod("StoreFurniture", Private)!.Invoke(system, new object[] { room, uid });
                    var placement = new ApartmentPlacement { Id = key, Furniture = "DLAptUtility" + key, X = 1, Y = 2 };
                    typeof(ApartmentSystem).GetMethod("MoveMapFurniture", Private)!.Invoke(system, new object[] { room, placement });
                    Assert.That(appliance.Storage.Count, Is.EqualTo(ingredients.Length), "Moving the microwave must keep its contents");
                }
                if (key == "KitchenAssembler")
                    entities.EventBus.RaiseLocalEvent(uid, new AssemblerStartCookMessage());
                else
                {
                    appliance.CurrentCookTimerTime = seconds;
                    entities.System<MicrowaveSystem>().Wzhzhzh(uid, appliance, null);
                }
                Assert.That(entities.HasComponent<ActiveMicrowaveComponent>(uid), Is.True, key);
                var active = entities.GetComponent<ActiveMicrowaveComponent>(uid);
                var recipe = pair.Server.ResolveDependency<IPrototypeManager>().Index(active.Recipe!.Value);
                Assert.That(recipe.Result.ToString(), Is.EqualTo(result), key + " selected " + recipe.ID);
                Assert.That(active.Portions, Is.EqualTo(1), key);
                Assert.That(recipe.ResultCount, Is.EqualTo(1), key);
                Assert.That(entities.GetComponent<TransformComponent>(uid).GridUid, Is.EqualTo(room.Grid), key);
            }
            Cook("KitchenElectricRange", 5, "FoodBreadBun", "FoodDoughSlice");
            Cook("KitchenMicrowave", 20, "FoodSnackPopcorn", "FoodCorn");
            Cook("KitchenAssembler", 0, "FoodCakeLemon", "FoodCakePlain", "FoodLemon", "FoodLemon", "FoodLemon");

            var heaters = entities.System<EntityHeaterSystem>();
            foreach (var (key, food) in foodOnHeaters)
            {
                var uid = room.Furniture[key];
                var placer = entities.GetComponent<ItemPlacerComponent>(uid);
                Assert.That(placer.PlacedEntities, Does.Contain(food), key);
                var temp = entities.GetComponent<TemperatureComponent>(food);
                var cold = temp.CurrentTemperature;
                heaters.Update(1);
                Assert.That(temp.CurrentTemperature, Is.EqualTo(cold), key + " must not cool food when off");
                typeof(EntityHeaterSystem).GetMethod("ChangeSetting", Private)!.Invoke(heaters,
                    new object[] { uid, EntityHeaterSetting.High, null, null });
                heaters.Update(1);
                Assert.That(temp.CurrentTemperature, Is.GreaterThan(cold), key);
            }

            var fryer = room.Furniture["KitchenDeepFryer"];
            var vat = entities.GetComponent<DeepFryerComponent>(fryer);
            Assert.That(entities.System<DeepFryerSystem>().GetOilVolume(fryer, vat) >= vat.SafeOilVolume, Is.True);
            var frying = entities.SpawnEntity("FoodTomato", coords);
            Assert.That(containers.Insert(frying, vat.Storage), Is.True);
            var grinder = room.Furniture["KitchenReagentGrinder"];
            var beaker = entities.System<ItemSlotsSystem>().GetItemOrNull(grinder, SharedReagentGrinder.BeakerSlotId);
            Assert.That(beaker, Is.Not.Null);
            var input = containers.EnsureContainer<Container>(grinder, SharedReagentGrinder.InputContainerId);
            Assert.That(containers.Insert(entities.SpawnEntity("FoodLemon", coords), input), Is.True);
            var start = new ReagentGrinderStartMessage(GrinderProgram.Juice);
            entities.EventBus.RaiseLocalEvent(grinder, start);
            Assert.That(entities.HasComponent<ActiveReagentGrinderComponent>(grinder), Is.True);
            if (!reload)
                return;

            var session = pair.Server.PlayerMan.Sessions.Single();
            Assert.That(system.SaveApartment(room), Is.True);
            typeof(ApartmentSystem).GetMethod("Cleanup", Private)!.Invoke(system, null);
            typeof(ApartmentSystem).GetMethod("OpenLobbyEditor", Private)!.Invoke(system, new object[] { session });
            room = system.Instances[session.UserId];
            foreach (var key in new[] { "KitchenElectricRange", "KitchenMicrowave", "KitchenAssembler" })
            {
                var uid = room.Furniture[key];
                Assert.That(entities.GetComponent<ActiveMicrowaveComponent>(uid).CookTimeRemaining, Is.Positive, key);
                Assert.That(entities.GetComponent<MicrowaveComponent>(uid).Storage.Count, Is.Positive, key);
            }
        });
        await pair.RunTicksSync(pair.Server.Timing.TickRate * 6);
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var room = entities.System<ApartmentSystem>().Instances[pair.Server.PlayerMan.Sessions.Single().UserId];
            var grinder = room.Furniture["KitchenReagentGrinder"];
            var beaker = entities.System<ItemSlotsSystem>().GetItemOrNull(grinder, SharedReagentGrinder.BeakerSlotId);
            var solutions = entities.System<SharedSolutionContainerSystem>();
            var fryer = room.Furniture["KitchenDeepFryer"];
            var vat = entities.GetComponent<DeepFryerComponent>(fryer);
            var currentOil = entities.System<DeepFryerSystem>().GetOilVolume(fryer, vat);
            Assert.That(solutions.TryGetSolution(fryer, "vat_oil", out _, out var oil), Is.True);
            var fried = vat.Storage.ContainedEntities.Single();
            Assert.That(entities.HasComponent<DeepFriedComponent>(fried), Is.True);
            Assert.That(currentOil, Is.EqualTo(oil!.GetReagentQuantity(new ReagentId("OilVegetable", null))));
            Assert.That(currentOil.Float(), Is.InRange(1f, 99.99f));
            Assert.That(entities.System<SharedContainerSystem>().Remove(fried, vat.Storage), Is.True);
            Assert.That(solutions.TryGetFitsInDispenser(beaker!.Value, out _, out var juice), Is.True);
            Assert.That(juice!.GetReagentQuantity(new ReagentId("JuiceLemon", null)).Float(), Is.GreaterThan(0));
        });
        await pair.RunTicksSync(pair.Server.Timing.TickRate * 16);
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var room = entities.System<ApartmentSystem>().Instances[pair.Server.PlayerMan.Sessions.Single().UserId];
            foreach (var result in new[] { "FoodBreadBun", "FoodSnackPopcorn", "FoodCakeLemon" })
                Assert.That(entities.EntityQuery<MetaDataComponent, TransformComponent>(true)
                    .Count(p => p.Item2.GridUid == room.Grid && p.Item1.EntityPrototype?.ID == result), Is.EqualTo(1), result);
            Assert.That(entities.EntityQuery<MetaDataComponent, TransformComponent>(true)
                .Count(p => p.Item2.GridUid == room.Grid && p.Item1.EntityPrototype?.ID == "FoodMeatCooked"),
                Is.EqualTo(2), "The range and grill should each cook one steak");
            if (!reload)
                return;

            var system = entities.System<ApartmentSystem>();
            var fryer = room.Furniture["KitchenDeepFryer"];
            var fryers = entities.System<DeepFryerSystem>();
            var remaining = fryers.GetOilVolume(fryer, entities.GetComponent<DeepFryerComponent>(fryer));
            Assert.That(system.SaveApartment(room), Is.True);
            typeof(ApartmentSystem).GetMethod("Cleanup", Private)!.Invoke(system, null);
            room = system.PrepareElevatorApartment(pair.Server.PlayerMan.Sessions.Single().UserId);
            fryer = room.Furniture["KitchenDeepFryer"];
            Assert.That(fryers.GetOilVolume(fryer, entities.GetComponent<DeepFryerComponent>(fryer)), Is.EqualTo(remaining));
            var beaker = entities.System<ItemSlotsSystem>().GetItemOrNull(
                room.Furniture["KitchenReagentGrinder"], SharedReagentGrinder.BeakerSlotId);
            Assert.That(entities.System<SharedSolutionContainerSystem>()
                .TryGetFitsInDispenser(beaker!.Value, out _, out var juice), Is.True);
            Assert.That(juice!.GetReagentQuantity(new ReagentId("JuiceLemon", null)).Float(), Is.Positive);
        });
        await pair.CleanReturnAsync();
    }
}
