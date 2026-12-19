using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Network;

namespace Content.Server.Database;

public sealed record PrivateLoadoutOwner(Guid Uid, string Name);
public sealed record PrivateLoadoutDetails(long Revision, PrivateLoadoutOwner[] Owners, PrivateLoadoutChange[] History, bool More);
public sealed record PrivateLoadoutEdit(Guid Uid, bool Grant, long ExpectedRevision, string Operator, string Comment);

public partial interface IServerDbManager
{
    Task<string[]> GetPrivateLoadouts(NetUserId user, CancellationToken cancel);
    Task<PrivateLoadoutDetails> GetPrivateLoadoutDetails(string item, int page);
    Task ChangePrivateLoadout(string item, PrivateLoadoutEdit edit);
}

public sealed partial class ServerDbManager
{
    public Task<string[]> GetPrivateLoadouts(NetUserId user, CancellationToken cancel)
        => RunDbCommand(() => _db.GetPrivateLoadouts(user, cancel));

    public Task<PrivateLoadoutDetails> GetPrivateLoadoutDetails(string item, int page)
        => RunDbCommand(() => _db.GetPrivateLoadoutDetails(item, page));

    public Task ChangePrivateLoadout(string item, PrivateLoadoutEdit edit)
        => RunDbCommand(() => _db.ChangePrivateLoadout(item, edit));
}

public abstract partial class ServerDbBase
{
    private static IQueryable<PrivateLoadoutChange> CurrentGrants(ServerDbContext db) =>
        db.PrivateLoadoutChanges.AsNoTracking().Where(row => row.Granted &&
            !db.PrivateLoadoutChanges.Any(next => next.Item == row.Item && next.UserId == row.UserId &&
                next.Revision > row.Revision));

    public async Task<string[]> GetPrivateLoadouts(NetUserId user, CancellationToken cancel)
    {
        await using var handle = await GetDb(cancel);
        return await CurrentGrants(handle.DbContext).Where(x => x.UserId == user.UserId)
            .Select(x => x.Item).ToArrayAsync(cancel);
    }

    public async Task<PrivateLoadoutDetails> GetPrivateLoadoutDetails(string item, int page)
    {
        await using var handle = await GetDb();
        var db = handle.DbContext;
        var changes = db.PrivateLoadoutChanges.AsNoTracking().Where(x => x.Item == item);
        var revision = await changes.MaxAsync(x => (long?) x.Revision) ?? 0;
        var owners = await CurrentGrants(db).Where(x => x.Item == item)
            .Select(x => new PrivateLoadoutOwner(x.UserId,
                db.Player.Where(p => p.UserId == x.UserId).Select(p => p.LastSeenUserName).FirstOrDefault() ?? x.Account))
            .ToArrayAsync();
        const int size = 50;
        var history = await changes.OrderByDescending(x => x.Revision).Skip(page * size).Take(size + 1).ToArrayAsync();
        return new(revision, owners.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            history.Take(size).ToArray(), history.Length > size);
    }

    public async Task ChangePrivateLoadout(string item, PrivateLoadoutEdit edit)
    {
        await using var handle = await GetDb();
        var db = handle.DbContext;
        await using var transaction = await db.Database.BeginTransactionAsync();
        await AccountCurrencyOperations.LockAccount(db, edit.Uid);
        var changes = db.PrivateLoadoutChanges.Where(x => x.Item == item);
        var revision = await changes.MaxAsync(x => (long?) x.Revision) ?? 0;
        if (edit.ExpectedRevision != revision)
            throw new InvalidOperationException("Список владельцев изменился. Обновите его перед повторной операцией.");
        var previous = await changes.Where(x => x.UserId == edit.Uid).OrderByDescending(x => x.Revision).FirstOrDefaultAsync();
        if ((previous?.Granted ?? false) == edit.Grant)
            throw new InvalidOperationException(edit.Grant ? "Доступ уже выдан." : "У игрока нет доступа.");

        var name = await db.Player.Where(p => p.UserId == edit.Uid).Select(p => p.LastSeenUserName).SingleOrDefaultAsync();
        if (name == null && edit.Grant)
            throw new ArgumentException("Игрок не найден на этом сервере.");
        db.PrivateLoadoutChanges.Add(new PrivateLoadoutChange
        {
            Item = item, Revision = revision + 1, UserId = edit.Uid, Account = name ?? previous!.Account,
            Granted = edit.Grant, OperatorName = edit.Operator, Comment = edit.Comment,
            ChangedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });

        if (!edit.Grant)
        {
            // Touch only matching selections, including offline slots. Never rewrite a whole profile.
            var choices = await db.Set<ProfileLoadout>()
                .Include(x => x.ProfileLoadoutGroup).ThenInclude(g => g.ProfileRoleLoadout)
                .Where(x => x.LoadoutName == item &&
                    x.ProfileLoadoutGroup.ProfileRoleLoadout.Profile.Preference.UserId == edit.Uid).ToListAsync();
            foreach (var choice in choices)
            {
                PreserveCustomization(choice.ProfileLoadoutGroup.ProfileRoleLoadout, choice);
                db.Remove(choice);
            }
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static void PreserveCustomization(ProfileRoleLoadout role, ProfileLoadout choice)
    {
        if (choice.Customization == null)
            return;
        var custom = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(role.Customizations ?? "{}") ?? new();
        if (custom.TryAdd(choice.LoadoutName, JsonSerializer.Deserialize<JsonElement>(choice.Customization)))
            role.Customizations = JsonSerializer.Serialize(custom);
    }
}
