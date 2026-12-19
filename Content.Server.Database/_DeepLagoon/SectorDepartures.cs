using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Content.Server.Database;

public static partial class EconomyOperations
{
    private const string DeparturePrefix = "sector:departure:";

    // The route, permanently marked lanes and service identity are computed by the server.
    // Reprice under the same lock as patrols, other victories and contract cancellation.
    public static async Task BeginSectorDeparture(ServerDbContext db, SectorDeparture trip, string[] marked,
        long now, CancellationToken cancel = default)
    {
        if (trip.Id == Guid.Empty || trip.User == Guid.Empty || trip.Route.Length < 2 || trip.Refunded || trip.Rewarded)
            throw new InvalidOperationException("Некорректный рейс");
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await Lock(db, cancel);
        var (_, world) = await VoyageUniverse(db, cancel);
        if (world.Closed || trip.Cycle != world.Cycle || !world.ContainsSector(trip.Route[^1]))
            throw new InvalidOperationException("Маршрут больше не доступен");
        if (trip.Order != Guid.Empty)
        {
            var order = await SectorRecord<SectorResearchOrder>(db, ResearchPrefix, trip.Order, cancel);
            if (order.Closed || order.Cycle != trip.Cycle || order.Sector != trip.Route[^1] || !ResearchOrderEnabled(order))
                throw new InvalidOperationException("Заказ уже закрыт или изменился. Обновите список заказов");
        }
        var risk = world.EncounterRisk(trip.Route, marked, now);
        if (trip.Pirates != (risk > 0 ? SectorTravelRules.Pirates(risk) : 0) || trip.Fight && risk == 0)
            throw new InvalidOperationException("Опасность маршрута изменилась. Выберите рейс заново");
        if (trip.Pirates == 0 && trip.Hire == Guid.Empty) return;

        if (await db.LagoonEconomyRecords.AnyAsync(r => r.Id == DeparturePrefix + trip.Id.ToString("N"), cancel))
            throw new InvalidOperationException("Этот вылет уже обработан");
        if (trip.Hire != Guid.Empty)
        {
            var hire = await SectorRecord<SectorCrewHire>(db, HirePrefix, trip.Hire, cancel);
            if (hire.Status != 1 || hire.Trip != Guid.Empty || hire.Provider != trip.User ||
                hire.ProviderProfile != trip.Profile || hire.Offer != trip.Service ||
                hire.Sector.Length != 0 && hire.Sector != trip.Route[^1])
                throw new InvalidOperationException("Договор найма изменился. Обновите список договоров");
            await SaveSectorRecord(db, HirePrefix, hire.Id, hire.Buyer, hire with { Trip = trip.Id }, cancel);
        }
        await LockUsers(db, [trip.User], cancel);
        var profile = await Profile(db, trip.User, trip.Profile, cancel);
        if (profile.Slot != trip.Slot) throw new InvalidOperationException("Персонаж изменился");
        if (trip.Pirates > 0 && !trip.Fight)
        {
            if (profile.BankBalance < SectorTravelRules.Toll)
                throw new InvalidOperationException("Для мирного пролёта нужно 5 000 спессо");
            profile.BankBalance -= SectorTravelRules.Toll;
            BankFinancialOperation.Record(db, trip.User, profile, SectorTravelRules.Toll, "sector_passage");
        }
        await SaveSectorRecord(db, DeparturePrefix, trip.Id, trip.User, trip, cancel);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
    }

    // Only server-side launch failure or the last defeat on the private orbit can settle the receipt.
    public static async Task<long> SettleSectorDeparture(ServerDbContext db, Guid id, bool launchFailed,
        long now, CancellationToken cancel = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await Lock(db, cancel);
        var trip = await SectorRecord<SectorDeparture>(db, DeparturePrefix, id, cancel);
        if (trip.Refunded || trip.Rewarded) return 0;
        long credit = 0;
        if (launchFailed)
        {
            if (trip.Hire != Guid.Empty)
            {
                var hire = await SectorRecord<SectorCrewHire>(db, HirePrefix, trip.Hire, cancel);
                if (hire.Trip == id && hire.Status == 1)
                    await SaveSectorRecord(db, HirePrefix, hire.Id, hire.Buyer, hire with { Trip = Guid.Empty }, cancel);
            }
            if (!trip.Fight && trip.Pirates > 0) credit = SectorTravelRules.Toll;
            trip = trip with { Refunded = true };
        }
        else
        {
            if (!trip.Fight || trip.Pirates is < 1 or > 3) throw new InvalidOperationException("В рейсе нет боевого заказа");
            var (row, world) = await VoyageUniverse(db, cancel);
            if (world.Cycle != trip.Cycle || world.Closed) return 0;
            world.ApplyCombat(trip.Route, 2, now);
            row.Data = System.Text.Json.JsonSerializer.Serialize(world);
            credit = trip.Pirates * SectorTravelRules.PirateReward;
            trip = trip with { Rewarded = true };
        }
        if (credit > 0)
        {
            await LockUsers(db, [trip.User], cancel);
            var profile = await Profile(db, trip.User, trip.Profile, cancel);
            profile.BankBalance = checked(profile.BankBalance + credit);
            BankFinancialOperation.Record(db, trip.User, profile, credit, launchFailed ? "sector_passage_refund" : "sector_pirate_reward");
        }
        await SaveSectorRecord(db, DeparturePrefix, id, trip.User, trip, cancel);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return credit;
    }

    public static async Task<bool> AdvanceSectorFrontier(ServerDbContext db, Guid cycle, int branch, long depth,
        long now, CancellationToken cancel = default)
    {
        if (branch is < 0 or >= SectorTravelRules.Branches || depth < 0 || depth == long.MaxValue) return false;
        await using var tx = await db.Database.BeginTransactionAsync(cancel);
        await Lock(db, cancel);
        var (row, world) = await VoyageUniverse(db, cancel);
        var current = SectorTravelRules.Node(branch, depth);
        if (world.Cycle != cycle || world.Closed || world.Frontier.GetValueOrDefault(branch) != depth ||
            !world.Known.Contains(current) || !world.Research.TryGetValue(current, out var research) ||
            research.Completed.Count < SectorTravelRules.PlanetCount(current, world.Seed)) return false;
        var anchor = SectorTravelRules.Node(branch, 0);
        if (depth >= 2)
        {
            var old = SectorTravelRules.Node(branch, depth - 1);
            if (world.Research.TryGetValue(old, out var prior) && prior.Leases.Count != 0) return false;
            world.Known.Remove(old);
            world.Research.Remove(old);
            world.Routes.Remove(VoyageWorld.Key(anchor, old));
        }
        world.Frontier[branch] = depth + 1;
        var lane = VoyageWorld.Key(anchor, SectorTravelRules.Node(branch, depth + 1));
        world.Routes[lane] = new VoyagePressure { Base = .505, Last = .505, At = now };
        row.Data = System.Text.Json.JsonSerializer.Serialize(world);
        await db.SaveChangesAsync(cancel);
        await tx.CommitAsync(cancel);
        return true;
    }
}
