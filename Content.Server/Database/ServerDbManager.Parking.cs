using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Network;

namespace Content.Server.Database;

public sealed record ParkingRestoreCharacter(int Slot, string Name, bool SaleRecorded);

public partial interface IServerDbManager
{
    Task<long> PayParkingAsync(NetUserId user, int slot, long amount, Guid operation, CancellationToken cancel = default);
    Task<ParkingCredit> CreditParkingAsync(NetUserId user, int slot, long amount, Guid operation, CancellationToken cancel = default);
    Task<ParkingRestoreCharacter?> GetParkingRestoreCharacter(Guid owner, int profile, Guid ship);
}
public sealed partial class ServerDbManager
{
    public Task<ParkingRestoreCharacter?> GetParkingRestoreCharacter(Guid owner, int profile, Guid ship)
        => RunDbCommand(() => _db.GetParkingRestoreCharacter(owner, profile, ship));

    public Task<ParkingCredit> CreditParkingAsync(NetUserId user, int slot, long amount, Guid operation, CancellationToken cancel = default)
    {
        DbWriteOpsMetric.Inc();
        return RunDbCommand(() => _db.CreditParkingAsync(user, slot, amount, operation, cancel));
    }

    public Task<long> PayParkingAsync(NetUserId user, int slot, long amount, Guid operation, CancellationToken cancel = default)
    {
        DbWriteOpsMetric.Inc();
        return RunDbCommand(() => _db.PayParkingAsync(user, slot, amount, operation, cancel));
    }
}
public abstract partial class ServerDbBase
{
    public async Task<ParkingRestoreCharacter?> GetParkingRestoreCharacter(Guid owner, int profile, Guid ship)
    {
        await using var db = await GetDb();
        var character = await db.DbContext.Profile.AsNoTracking()
            .Where(p => p.Id == profile && p.Preference.UserId == owner)
            .Select(p => new { p.Slot, p.CharacterName }).SingleOrDefaultAsync();
        if (character == null)
            return null;

        var bankReceipt = $"parking-sale:{owner:N}:{ship:N}";
        var firstPayment = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"parking-economy:{ship:N}:0"))[..16]);
        var sectorReceipt = $"economy:npc:{firstPayment:N}";
        var sale = await db.DbContext.LagoonEconomyRecords.AsNoTracking()
            .AnyAsync(entry => entry.UserId == owner && (entry.Id == bankReceipt || entry.Id == sectorReceipt));
        return new(character.Slot, character.CharacterName, sale);
    }

    public async Task<ParkingCredit> CreditParkingAsync(NetUserId user, int slot, long amount, Guid operation, CancellationToken cancel = default)
    {
        await using var db = await GetDb(cancel);
        return await ParkingBankOperations.Credit(db.DbContext, user.UserId, slot, amount, operation, cancel);
    }

    public async Task<long> PayParkingAsync(NetUserId user, int slot, long amount, Guid operation, CancellationToken cancel = default)
    {
        await using var db = await GetDb(cancel);
        return await ParkingBankOperations.Debit(db.DbContext, user.UserId, slot, amount, operation, cancel);
    }
}
