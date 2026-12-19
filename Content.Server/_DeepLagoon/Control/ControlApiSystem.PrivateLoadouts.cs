using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared.Preferences.Loadouts;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;

namespace Content.Server._DeepLagoon.Control;

public sealed partial class ControlApiSystem
{
    [Dependency] private IServerDbManager _database = default!;
    [Dependency] private IServerPreferencesManager _preferences = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;

    private sealed record PrivateRequest(string Action, string? Item, int Page, Guid Uid, long? ExpectedRevision,
        bool Confirmed, string? ActorName, string? Comment);

    public async Task<object> PrivateLoadouts(JsonElement payload)
    {
        var request = payload.Deserialize<PrivateRequest>(Json) ?? throw new ArgumentException("Нужен запрос.");
        if (request.Action == "list")
        {
            var rows = _prototypes.EnumeratePrototypes<LoadoutPrototype>()
                .Where(item => item.PersonalPrivate && item.PersonalItems.Count > 0)
                .Select(item => new { id = item.ID, name = _prototypes.Index(item.PersonalItems[0]).Name })
                .OrderBy(item => item.name).ThenBy(item => item.id).ToArray();
            return new { rows };
        }

        if (request.Item is not { Length: > 0 } id || !_prototypes.TryIndex<LoadoutPrototype>(id, out var item) ||
            !item.PersonalPrivate || item.PersonalItems.Count == 0)
            throw new ArgumentException("Личный предмет не найден. Обновите каталог.");

        if (request.Action == "details" && request.Page is >= 0 and <= 1000000)
            return await _database.GetPrivateLoadoutDetails(id, request.Page);

        var actor = request.ActorName?.Trim();
        var comment = request.Comment?.Trim() ?? "";
        if (request.Action is not ("grant" or "revoke") || !request.Confirmed || request.Uid == Guid.Empty ||
            request.ExpectedRevision is not >= 0 || actor is not { Length: > 0 and <= 128 } || comment.Length > 500)
            throw new ArgumentException("Проверьте аккаунт, оператора, подтверждение и комментарий (до 500 символов).");

        var grant = request.Action == "grant";
        await _database.ChangePrivateLoadout(id, new PrivateLoadoutEdit(request.Uid, grant, request.ExpectedRevision.Value, actor, comment));
        _preferences.ChangePrivateAccess(new NetUserId(request.Uid), id, grant);
        return new { applied = true };
    }
}
