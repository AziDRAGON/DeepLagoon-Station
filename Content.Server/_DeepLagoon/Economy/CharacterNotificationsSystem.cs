using System.Linq;
using System.Threading.Tasks;
using Content.Server.CartridgeLoader;
using Content.Server.Database;
using Content.Server._NF.Bank;
using Content.Shared._DeepLagoon.Economy;
using Content.Shared.CartridgeLoader;
using Content.Shared.PDA;
using Robust.Server.Player;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.Economy;

[RegisterComponent]
public sealed partial class CharacterNotificationsCartridgeComponent : Component;

/// <summary>Private character history. Personal snapshots are sent to a session, never cached on a PDA entity.</summary>
public sealed partial class CharacterNotificationsSystem : EntitySystem
{
    [Dependency] private IServerDbManager _db = default!;
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private CartridgeLoaderSystem _loader = default!;
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private IGameTiming _timing = default!;
    private readonly Dictionary<(Guid User, int Profile), HashSet<string>> _sent = new();
    private readonly Dictionary<Guid, TimeSpan> _requests = new();
    private TimeSpan _next;
    private bool _polling;
    public override void Initialize()
    {
        SubscribeNetworkEvent<CharacterNotificationsRefresh>(OnRequest);
    }
    public bool CanRead(Robust.Shared.Player.ICommonSession session, EntityUid pda)
        => session.AttachedEntity is { } actor && Exists(pda) && Transform(pda).ParentUid == actor && HasComp<PdaComponent>(pda) &&
            _ui.IsUiOpen(pda, PdaUiKey.Key, actor) && TryComp<CartridgeLoaderComponent>(pda, out var loader) &&
            loader.ActiveProgram is { } program && HasComp<CharacterNotificationsCartridgeComponent>(program);

    // Slot numbers can be reused. Require the current body and its bound profile
    // to agree with the database before marking anything read or delivering it.
    internal bool StillCurrent(Robust.Shared.Player.ICommonSession session, EntityUid actor, int slot, int profile)
        => session.AttachedEntity == actor && !TerminatingOrDeleted(actor) &&
            TryComp<BankCharacterComponent>(actor, out var owner) && owner.User == session.UserId.UserId &&
            owner.Slot == slot && profile > 0 && owner.Profile == profile && _bank.IsCharacter(session, slot);

    private async void OnRequest(CharacterNotificationsRefresh request, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!TryGetEntity(request.Pda, out var pda) || pda is not { } device || !CanRead(session, device)) return;
        if (_requests.TryGetValue(session.UserId.UserId, out var next) && _timing.RealTime < next) return;
        _requests[session.UserId.UserId] = _timing.RealTime + TimeSpan.FromSeconds(1);
        try
        {
            if (!_bank.TryGetCharacter(session, out _, out _, out var slot)) return;
            var actor = session.AttachedEntity!.Value;
            if (await _db.GetCharacterProfileIdAsync(session.UserId, slot) is not { } profile ||
                !StillCurrent(session, actor, slot, profile) || !CanRead(session, device)) return;
            var notices = await _db.ReadCharacterNotificationsAsync(session.UserId.UserId, profile, request.MarkRead);
            if (!StillCurrent(session, actor, slot, profile) || !CanRead(session, device)) return;
            RaiseNetworkEvent(new CharacterNotificationsSnapshot(request.Pda, GetNetEntity(actor), notices.Select(n =>
                new CharacterNoticeView(n.Id, n.Created, n.Title, n.Text, n.Amount, n.Read)).ToArray()), session);
        }
        catch (Exception e) { Log.Warning($"Character notification history deferred: {e.Message}"); }
    }
    public override void Update(float frameTime)
    {
        if (_polling || _timing.RealTime < _next) return;
        _next = _timing.RealTime + TimeSpan.FromSeconds(10);
        _ = Poll();
    }
    private async Task Poll()
    {
        _polling = true;
        try
        {
            // Finish enumeration before any await. The holder is checked again
            // after each read, including when a device changes hands mid-poll.
            var devices = new Dictionary<EntityUid, EntityUid>();
            var query = EntityQueryEnumerator<PdaComponent, TransformComponent>();
            while (query.MoveNext(out var pda, out _, out var transform))
                devices.TryAdd(transform.ParentUid, pda);
            foreach (var session in _players.Sessions.ToArray())
            {
                if (session.AttachedEntity is not { } actor || !devices.TryGetValue(actor, out var device) ||
                    !_bank.TryGetCharacter(session, out _, out _, out var slot)) continue;
                if (await _db.GetCharacterProfileIdAsync(session.UserId, slot) is not { } profile ||
                    !StillCurrent(session, actor, slot, profile) || !HeldBy(device, actor)) continue;
                var notices = await _db.ReadCharacterNotificationsAsync(session.UserId.UserId, profile, false);
                if (!StillCurrent(session, actor, slot, profile) || !HeldBy(device, actor)) continue;
                var key = (session.UserId.UserId, profile);
                if (!_sent.TryGetValue(key, out var sent)) _sent[key] = sent = new();
                var fresh = notices.Where(n => !n.Read && !sent.Contains(n.Id)).ToArray();
                if (fresh.Length > 0)
                    _loader.SendNotification(device, fresh[0].Title,
                        fresh.Length == 1 ? fresh[0].Text : $"Новых уведомлений: {fresh.Length}. Откройте «Уведомления».");
                sent.IntersectWith(notices.Select(n => n.Id));
                sent.UnionWith(notices.Select(n => n.Id));
            }
            if (_sent.Count > 256) _sent.Clear();
        }
        catch (Exception e) { Log.Warning($"PDA notification delivery deferred: {e.Message}"); }
        finally { _polling = false; }
    }

    private bool HeldBy(EntityUid device, EntityUid actor)
        => !TerminatingOrDeleted(device) && HasComp<PdaComponent>(device) && Transform(device).ParentUid == actor;
}
