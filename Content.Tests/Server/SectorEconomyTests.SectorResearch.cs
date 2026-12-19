using Content.Shared.Database;
using System;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Voyages;
using Content.Shared.Preferences;
using Moq;
using NUnit.Framework;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;
namespace Content.Tests.Server;
public sealed partial class SectorEconomyTests
{
#if DEBUG
    [Test]
    public async Task AutomaticResearchFundsEveryAvailableSectorWithoutBankAccountsAndRefreshNeverRenewsEscrow()
    {
        var world = await ReadWorld();
        AutomaticSectorResearchTarget[] targets = [new("echo", 3, 6000), new("frontier", 4, 8000)];
        await using (var db = new SqliteServerDbContext(_options))
        {
            var result = await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, targets, 1000);
            Assert.That(result.Created, Is.EqualTo(2)); Assert.That(result.NextRefresh, Is.EqualTo(901000));
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
        }
        Guid orderId;
        await using (var db = new SqliteServerDbContext(_options))
        {
            var board = await EconomyOperations.ReadSectorResearch(db, world.Cycle, _user, await ProfileId(_user));
            Assert.That(board.Orders.All(o => o.Automatic && o.User == Guid.Empty && o.Buyer == "Исследовательский фонд Центкома"), Is.True);
            orderId = board.Orders.Single(o => o.Sector == "echo").Id;
            Assert.That((await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, targets, 2000)).NextRefresh, Is.EqualTo(901000));
            var trip = Guid.NewGuid(); var run = Guid.NewGuid();
            await EconomyOperations.LeaseSectorPlanet(db, world.Cycle, "echo", 0, 3, trip, run, false);
            Assert.That(await EconomyOperations.CompleteSectorPlanet(db, world.Cycle, "echo", 0, trip, run, _user, await ProfileId(_user), Guid.Empty, 20), Is.EqualTo(2000));
        }
        await using (var db = new SqliteServerDbContext(_options))
        {
            var result = await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, targets, 901000);
            Assert.That(result.Created, Is.Zero); Assert.That(result.NextRefresh, Is.EqualTo(1801000));
            var order = (await EconomyOperations.ReadSectorResearch(db, world.Cycle, _user, await ProfileId(_user))).Orders.Single(o => o.Id == orderId);
            Assert.That(order.Remaining, Is.EqualTo(4000)); Assert.That(order.Paid, Is.EquivalentTo(new[] { 0 }));
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(802000));
        }
    }
    [Test]
    public async Task AutomaticResearchAddsNewFrontiersWithoutDelayingRefreshAndNeverPaysPreviouslyExploredPlanets()
    {
        var world = await ReadWorld(); var profile = await ProfileId(_user); var trip = Guid.NewGuid(); var run = Guid.NewGuid();
        await using var db = new SqliteServerDbContext(_options);
        await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, [new("frontier", 4, 8000)], 1000);
        await EconomyOperations.LeaseSectorPlanet(db, world.Cycle, "echo", 0, 3, trip, run, false);
        Assert.That(await EconomyOperations.CompleteSectorPlanet(db, world.Cycle, "echo", 0, trip, run, _user, profile, Guid.Empty, 20), Is.Zero);
        var added = await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, [new("frontier", 4, 8000), new("echo", 3, 6000)], 2000);
        Assert.That(added.Created, Is.EqualTo(1)); Assert.That(added.NextRefresh, Is.EqualTo(901000));
        var grant = (await EconomyOperations.ReadSectorResearch(db, world.Cycle, _user, profile)).Orders.Single(o => o.Sector == "echo");
        Assert.That(grant.Remaining, Is.EqualTo(4000)); Assert.That(grant.Paid, Does.Contain(0));
        for (var i = 1; i < 3; i++)
        {
            await EconomyOperations.LeaseSectorPlanet(db, world.Cycle, "echo", i, 3, trip, run, false);
            Assert.That(await EconomyOperations.CompleteSectorPlanet(db, world.Cycle, "echo", i, trip, run, _user, profile, Guid.Empty, 20), Is.EqualTo(2000));
        }
        Assert.That((await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, [new("echo", 3, 6000)], 1801000)).Created, Is.Zero);
        Assert.That((await EconomyOperations.ReadSectorResearch(db, world.Cycle, _user, profile)).Orders.Any(o => o.Sector == "echo"), Is.False);
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(804000));
        await EconomyOperations.CloseVoyageWorld(db, world.Cycle);
        Assert.That((await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, [new("echo", 3, 6000)], 2701000)).Created, Is.Zero);
    }
    [Test]
    public async Task AutomaticResearchFrequencyCanChangeWithoutRefillingAnExistingGrant()
    {
        var world = await ReadWorld(); await using var db = new SqliteServerDbContext(_options);
        AutomaticSectorResearchTarget[] targets = [new("echo", 3, 6000)];
        await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, targets, 1000);
        var refreshed = await EconomyOperations.RefreshAutomaticSectorResearch(db, world.Cycle, [new("echo", 3, 42000)], 2000, 45000);
        Assert.That(refreshed.NextRefresh, Is.EqualTo(47000)); Assert.That(refreshed.Created, Is.Zero);
        Assert.That((await EconomyOperations.ReadSectorResearch(db, world.Cycle, _user, await ProfileId(_user))).Orders.Single().Remaining, Is.EqualTo(6000));
    }
#endif
    private async Task<SectorResearchOrder> ResearchOrder(long amount = 6000)
    {
        var world = await ReadWorld(); var profile = await ProfileId(_user);
        var order = new SectorResearchOrder(Guid.NewGuid(), world.Cycle, "echo", "Исследователь", amount, amount, _user, profile, 0, 0, 3, new());
        await using var db = new SqliteServerDbContext(_options); return await EconomyOperations.PublishSectorResearch(db, order);
    }
    [Test]
    public async Task CooperativePlanetPaysOneFiniteFundSplitAcrossCaptainsAndCannotPayAgain()
    {
        var order = await ResearchOrder(6003); var second = await ProfileId(_user, 1);
        var trip = Guid.NewGuid(); var run = Guid.NewGuid();
        await using var db = new SqliteServerDbContext(_options);
        await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 0, 3, trip, run, false);
        SectorResearchParticipant[] teams = [new(_user, order.Profile, Guid.Empty), new(_user, second, Guid.Empty), new(_user, second, Guid.Empty)];
        var payments = await EconomyOperations.CompleteSectorPlanetTeams(db, order.Cycle, "echo", 0, trip, run, teams, 20);
        Assert.That(payments, Has.Length.EqualTo(2)); Assert.That(payments.Sum(p => p.Amount), Is.EqualTo(2001));
        Assert.That(payments.Max(p => p.Amount) - payments.Min(p => p.Amount), Is.EqualTo(1));
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000 - 6003 + payments.Single(p => p.Profile == order.Profile).Amount));
        Assert.That((await EconomyOperations.Read(db, _user, 1)).Bank, Is.EqualTo(500000 + payments.Single(p => p.Profile == second).Amount));
        Assert.That((await EconomyOperations.ReadSectorResearch(db, order.Cycle, _user, order.Profile)).Orders.Single().Remaining, Is.EqualTo(4002));
        Assert.That(await EconomyOperations.CompleteSectorPlanetTeams(db, order.Cycle, "echo", 0, trip, run, teams, 20), Is.Empty);
    }
    private async Task<SectorCrewService> HumanService(int slot = 1, long price = 10000)
    {
        var profile = await ProfileId(_user, slot);
        var service = new SectorCrewService(Guid.NewGuid(), _user, profile, slot, "Капитан", "Шаттл", "Разведка и сопровождение", 3, 2, price, Vessel: Guid.NewGuid());
        await using var db = new SqliteServerDbContext(_options); await EconomyOperations.PublishSectorCrew(db, service); return service;
    }
    [Test]
    public async Task SectorResearchReservesRealMoneyPaysOnlyOnceForACompletedPlanetAndRefundsOnlyRemainingPool()
    {
        var order = await ResearchOrder(); var trip = Guid.NewGuid(); var run = Guid.NewGuid();
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.PublishSectorResearch(db, order);
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(794000));
            await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 0, 3, trip, run, false);
            Assert.That(await EconomyOperations.CompleteSectorPlanet(db, order.Cycle, "echo", 0, trip, run, _user, order.Profile, Guid.Empty, 20), Is.EqualTo(2000));
            Assert.That(await EconomyOperations.CompleteSectorPlanet(db, order.Cycle, "echo", 0, trip, run, _user, order.Profile, Guid.Empty, 20), Is.Zero);
        }
        await using (var db = new SqliteServerDbContext(_options))
        {
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(796000));
            Assert.That((await EconomyOperations.Read(db, _user, 1)).Bank, Is.EqualTo(500000));
            await EconomyOperations.CancelSectorResearch(db, order.Id, _user, order.Profile); await EconomyOperations.CancelSectorResearch(db, order.Id, _user, order.Profile);
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
        }
    }
    [Test]
    public async Task SectorResearchRequiresItsRealLeaseAndAnAbandonedPlanetDoesNotIncreaseProgressOrPay()
    {
        var order = await ResearchOrder(); var trip = Guid.NewGuid(); var run = Guid.NewGuid();
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 0, 3, trip, run, false);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.CompleteSectorPlanet(db, order.Cycle, "echo", 0, Guid.NewGuid(), run, _user, order.Profile, Guid.Empty, 20));
        }
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 0, 3, trip, run, true);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.CompleteSectorPlanet(db, order.Cycle, "echo", 0, trip, run, _user, order.Profile, Guid.Empty, 20));
        }
        var world = await ReadWorld(false);
        Assert.That(world.Research["echo"].Completed, Is.Empty);
        await using (var db = new SqliteServerDbContext(_options)) Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(794000));
    }
    [Test]
    public async Task SectorPlanetLeaseBlocksConcurrentTeamsAndCanBeRecoveredAfterAProcessRestart()
    {
        var order = await ResearchOrder(); var trip = Guid.NewGuid(); var run = Guid.NewGuid(); var nextTrip = Guid.NewGuid(); var nextRun = Guid.NewGuid();
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 1, 3, trip, run, false);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 1, 3, nextTrip, run, false));
        }
        await using (var db = new SqliteServerDbContext(_options)) await EconomyOperations.LeaseSectorPlanet(db, order.Cycle, "echo", 1, 3, nextTrip, nextRun, false);
        await using (var db = new SqliteServerDbContext(_options))
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.CompleteSectorPlanet(db, order.Cycle, "echo", 1, trip, run, _user, order.Profile, Guid.Empty, 20));
        await using (var db = new SqliteServerDbContext(_options))
            Assert.That(await EconomyOperations.CompleteSectorPlanet(db, order.Cycle, "echo", 1, nextTrip, nextRun, _user, order.Profile, Guid.Empty, 20), Is.EqualTo(2000));
    }
    [Test]
    public async Task HumanCrewHireEscrowWaitsForAcceptanceAndCompletionAndCannotPayTwiceOrChangeTheQuotedPrice()
    {
        await ReadWorld(); var offer = await HumanService(); var profile = await ProfileId(_user); var operation = Guid.NewGuid();
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.HireSectorCrew(db, operation, offer.Id, _user, profile, "Заказчик", "echo", 10000);
            await EconomyOperations.HireSectorCrew(db, operation, offer.Id, _user, profile, "Заказчик", "echo", 10000);
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(790000));
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.SectorHireAction(db, operation, _user, profile, "confirm"));
        }
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.SectorHireAction(db, operation, _user, offer.Profile, "accept");
            await EconomyOperations.SectorHireAction(db, operation, _user, offer.Profile, "finish");
            await EconomyOperations.SectorHireAction(db, operation, _user, profile, "confirm");
            await EconomyOperations.SectorHireAction(db, operation, _user, profile, "confirm");
            Assert.That((await EconomyOperations.Read(db, _user, 1)).Bank, Is.EqualTo(510000));
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(790000));
        }
        var changed = offer with { Price = 15000 };
        await using (var db = new SqliteServerDbContext(_options)) await EconomyOperations.PublishSectorCrew(db, changed);
        await using (var db = new SqliteServerDbContext(_options))
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.HireSectorCrew(db, Guid.NewGuid(), offer.Id, _user, profile, "Заказчик", "echo", 10000));
    }
    [Test]
    public async Task HumanCrewCannotBeHiredTwiceAndFailureReturnsOnlyItsEscrowToTheCorrectCharacter()
    {
        await ReadWorld(); var offer = await HumanService(); var profile = await ProfileId(_user); var hire = Guid.NewGuid();
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.HireSectorCrew(db, hire, offer.Id, _user, profile, "Заказчик", "echo", offer.Price);
            Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.HireSectorCrew(db, Guid.NewGuid(), offer.Id, _user, profile, "Заказчик", "echo", offer.Price));
            var otherViewer = await EconomyOperations.ReadSectorResearch(db, (await ReadWorld()).Cycle, Guid.NewGuid(), 1);
            Assert.That(otherViewer.BusyOffers, Does.Contain(offer.Id));
            Assert.That(otherViewer.Hires, Is.Empty, "Another buyer sees occupancy, never private contracts.");
        }
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.SectorHireAction(db, hire, _user, offer.Profile, "accept");
            await EconomyOperations.SectorHireAction(db, hire, _user, offer.Profile, "fail");
            await EconomyOperations.SectorHireAction(db, hire, _user, offer.Profile, "fail");
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
            Assert.That((await EconomyOperations.Read(db, _user, 1)).Bank, Is.EqualTo(500000));
        }
    }
    [Test]
    public async Task NormalRoundClosureRefundsUnspentResearchAndUnfulfilledHumanContracts()
    {
        var order = await ResearchOrder(); var offer = await HumanService();
        await using (var db = new SqliteServerDbContext(_options))
        { await EconomyOperations.HireSectorCrew(db, Guid.NewGuid(), offer.Id, _user, order.Profile, "Заказчик", "echo", offer.Price); }
        await using (var db = new SqliteServerDbContext(_options)) await EconomyOperations.CloseVoyageWorld(db, order.Cycle);
        await using (var db = new SqliteServerDbContext(_options))
        {
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
            var board = await EconomyOperations.ReadSectorResearch(db, order.Cycle, _user, order.Profile);
            Assert.That(board.Orders, Is.Empty); Assert.That(board.Hires.Single().Status, Is.EqualTo(5));
        }
    }
    [Test]
    public async Task IndependentBattlesPayOnceEachAndQuietEvenMarkedRoutesForThirtyMinutes()
    {
        var world = await ReadWorld();
        var profile = await ProfileId(_user);
        var other = Guid.NewGuid();
        await using (var setup = new SqliteServerDbContext(_options))
        {
            setup.Preference.Add(new Preference { UserId = other, AdminOOCColor = "#FF0000" });
            await setup.SaveChangesAsync();
        }
        var backend = new ServerDbSqlite(() => _options, true, Mock.Of<IConfigurationManager>(), true, Mock.Of<ISawmill>());
        await backend.SaveCharacterSlotAsync(new NetUserId(other), new HumanoidCharacterProfile().WithBankBalance(100000), 0);
        var route = new[] { "colossus", "helios", "sector-7-0" };
        var first = new SectorDeparture(Guid.NewGuid(), world.Cycle, _user, profile, 0, Guid.Empty, Guid.Empty, route, 2, true);
        var second = first with { Id = Guid.NewGuid(), User = other, Profile = await ProfileId(other) };
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.BeginSectorDeparture(db, first, VoyageRoutes, 1000);
            await EconomyOperations.BeginSectorDeparture(db, second, VoyageRoutes, 1001);
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
            Assert.That(await EconomyOperations.SettleSectorDeparture(db, first.Id, false, 1100), Is.EqualTo(20000));
            Assert.That(await EconomyOperations.SettleSectorDeparture(db, first.Id, false, 1101), Is.Zero);
            Assert.That(await EconomyOperations.SettleSectorDeparture(db, second.Id, false, 1200), Is.EqualTo(20000));
            Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(820000));
            Assert.That((await EconomyOperations.Read(db, other, 0)).Bank, Is.EqualTo(120000));
        }
        world = await ReadWorld(false, 500000);
        Assert.That(world.EncounterRisk(route, VoyageRoutes, 1801199), Is.Zero);
        Assert.That(world.EncounterRisk(route, VoyageRoutes, 1801201), Is.Positive);
        await using var verify = new SqliteServerDbContext(_options);
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EconomyOperations.BeginSectorDeparture(verify, first with { Id = Guid.NewGuid() }, VoyageRoutes, 1201));
        await EconomyOperations.BeginSectorDeparture(verify, first with { Id = Guid.NewGuid(), Pirates = 0, Fight = false }, VoyageRoutes, 1201);
        Assert.That((await EconomyOperations.Read(verify, _user, 0)).Bank, Is.EqualTo(820000));
    }

    [Test]
    public async Task PassageChargesOnceForTheWholePathAndRefundsOnlyFailedLaunches()
    {
        var world = await ReadWorld();
        var profile = await ProfileId(_user);
        var trip = new SectorDeparture(Guid.NewGuid(), world.Cycle, _user, profile, 0, Guid.Empty, Guid.Empty,
            ["colossus", "helios", "sector-7-0"], 2, false);
        await using var db = new SqliteServerDbContext(_options);
        var order = new SectorResearchOrder(Guid.NewGuid(), world.Cycle, trip.Route[^1], "Test", 100, 100,
            _user, profile, 0, 0, 3, new());
        await EconomyOperations.PublishSectorResearch(db, order);
        await EconomyOperations.CancelSectorResearch(db, order.Id, _user, profile);
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EconomyOperations.BeginSectorDeparture(db, trip with { Order = order.Id }, VoyageRoutes, 1000));
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EconomyOperations.BeginSectorDeparture(db, trip with { Pirates = 0 }, VoyageRoutes, 1000));
        await EconomyOperations.BeginSectorDeparture(db, trip, VoyageRoutes, 1000);
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(795000));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.BeginSectorDeparture(db, trip, VoyageRoutes, 1001));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.SettleSectorDeparture(db, trip.Id, false, 1002));
        Assert.That(await EconomyOperations.SettleSectorDeparture(db, trip.Id, true, 1002), Is.EqualTo(5000));
        Assert.That(await EconomyOperations.SettleSectorDeparture(db, trip.Id, true, 1003), Is.Zero);
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
        var character = (await db.Profile.FindAsync(profile))!;
        character.BankBalance = 4999;
        await db.SaveChangesAsync();
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EconomyOperations.BeginSectorDeparture(db, trip with { Id = Guid.NewGuid() }, VoyageRoutes, 1100));
        await EconomyOperations.BeginSectorDeparture(db, trip with { Id = Guid.NewGuid(), Fight = true }, VoyageRoutes, 1101);
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(4999));
        character.BankBalance = 5000;
        await db.SaveChangesAsync();
        await EconomyOperations.BeginSectorDeparture(db, trip with { Id = Guid.NewGuid() }, VoyageRoutes, 1102);
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.Zero);
    }

    [Test]
    public async Task AcceptedCrewCanOnlyBeDismissedByBuyerBeforeLaunchAndRefundsOnce()
    {
        var world = await ReadWorld();
        var offer = await HumanService();
        var buyer = await ProfileId(_user);
        var id = Guid.NewGuid();
        await using var db = new SqliteServerDbContext(_options);
        await EconomyOperations.HireSectorCrew(db, id, offer.Id, _user, buyer, "Заказчик", "helios", offer.Price);
        await EconomyOperations.SectorHireAction(db, id, _user, offer.Profile, "accept");
        var trip = new SectorDeparture(Guid.NewGuid(), world.Cycle, _user, offer.Profile, 1, id, offer.Id, ["colossus", "helios"], 0, false);
        await EconomyOperations.BeginSectorDeparture(db, trip, [], 1000);
        Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.SectorHireAction(db, id, _user, buyer, "dismiss"));
        await EconomyOperations.SettleSectorDeparture(db, trip.Id, true, 1001);
        Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.SectorHireAction(db, id, _user, offer.Profile, "dismiss"));
        await EconomyOperations.SectorHireAction(db, id, _user, buyer, "dismiss");
        await EconomyOperations.SectorHireAction(db, id, _user, buyer, "dismiss");
        Assert.That((await EconomyOperations.Read(db, _user, 0)).Bank, Is.EqualTo(800000));
        Assert.That((await EconomyOperations.Read(db, _user, 1)).Bank, Is.EqualTo(500000));
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await EconomyOperations.BeginSectorDeparture(db, trip with { Id = Guid.NewGuid() }, [], 1100));
    }

    [Test]
    public async Task DeepFrontierKeepsOnlyTwoGenerationsAndRejectsLateWrites()
    {
        var world = await ReadWorld();
        for (var depth = 0; depth < 40; depth++)
        {
            var id = SectorTravelRules.Node(0, depth);
            world.Known.Add(id);
            world.Research[id] = new SectorResearchProgress { Completed = Enumerable.Range(0, SectorResearchDefinition.Count(id, world.Seed)).ToHashSet() };
            await SaveWorld(world);
            await using var db = new SqliteServerDbContext(_options);
            Assert.That(await EconomyOperations.AdvanceSectorFrontier(db, world.Cycle, 0, depth, 1000), Is.True);
            Assert.That(await EconomyOperations.AdvanceSectorFrontier(db, world.Cycle, 0, depth, 1000), Is.False);
            world = await ReadWorld(false, 1000);
            Assert.That(world.Frontier[0], Is.EqualTo(depth + 1));
            Assert.That(world.Research.Count, Is.LessThanOrEqualTo(2));
            Assert.That(world.Known.Count, Is.LessThanOrEqualTo(2));
            Assert.That(world.Routes.Count, Is.LessThanOrEqualTo(VoyageRoutes.Length + 2));
        }
        await using var verify = new SqliteServerDbContext(_options);
        await EconomyOperations.DiscoverSector(verify, world.Cycle, SectorTravelRules.Node(0, 1));
        Assert.That((await ReadWorld()).Known, Does.Not.Contain(SectorTravelRules.Node(0, 1)));
    }
    [TestCase(1, 0, 1)]
    [TestCase(30, 5, 20)]
    [TestCase(3000, 100, 100)]
    public void HumanSectorFlightNeverExceedsTwentySeconds(int minutes, float startup, float travel)
        => Assert.That(SectorResearchDefinition.FlightTime(minutes, startup, travel), Is.InRange(5, 20));
}
