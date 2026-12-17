using System.Linq;
using System.Threading.Tasks;
using Content.Server.GameTicking;
using Content.Server._DeepLagoon.Currency;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.GameTicking;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Apartments;

public sealed partial class ApartmentSystem
{
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private LagoonCoinSystem _coins = default!;
    private readonly Dictionary<NetUserId, Guid> _shopTokens = new();
    private readonly Dictionary<NetUserId, Instance> _lobbyEditors = new();
    private readonly List<Instance> _retiring = new();
    private readonly HashSet<NetUserId> _shopping = new();
    private readonly Dictionary<NetUserId, TaskCompletionSource> _shopWrites = new();
    [Dependency] private Content.Server.Database.IServerDbManager _economyDatabase = default!;
    [Dependency] private LagoonEconomySystem _economy = default!;
    private bool InLobby(ICommonSession session) => _ticker.PlayerGameStatuses.TryGetValue(session.UserId, out var state) && state != PlayerGameStatus.JoinedGame;
    private bool CanManage(ICommonSession session) => !_catalogEditing && !_closingPersistence && Enabled && session.Channel.IsConnected && (InLobby(session) ||
        _visits.TryGetValue(session.UserId, out var visit) && visit.Apartment.Owner == session.UserId && session.AttachedEntity == visit.Body &&
        Transform(visit.Body).GridUid == visit.Apartment.Grid && !HasComp<ApartmentTripPendingComponent>(visit.Body));
    private bool Available(ApartmentTemplatePrototype template) => template.Available && template.Map != null && template.Price >= 0;
    private bool OwnsTemplate(NetUserId owner, ApartmentTemplatePrototype template) => Store.Owned(owner.UserId, template.ID) ||
        _economy.Cached(owner)?.State.Apartments.Contains(template.ID) == true ||
        template.ExistingOnly && Store.HasLayout(owner.UserId, template.ID);
    private bool CanSelectTemplate(NetUserId owner, ApartmentTemplatePrototype template) =>
        CatalogOwnerAllowed(template.ID, owner) && Available(template) && (CatalogEnabled("template", template.ID) || OwnsTemplate(owner, template)) && (!(template.ExistingOnly || template.GrantOnly) || OwnsTemplate(owner, template));
    private ApartmentDelta? SelectedLayout(NetUserId owner)
    {
        var saved = Store.Load(owner.UserId);
        if (saved == null && _instances.TryGetValue(owner, out var old) && !Available(old.Template))
        {
            saved = ApartmentLayout.Diff(old.Template, CurrentLayout(old), 1, MapBaseline(old));
            if (!Store.Save(owner.UserId, saved, 0)) saved = Store.Load(owner.UserId);
        }
        if (saved != null && (!TryTemplate(saved.Template, out var previous) || !CanSelectTemplate(owner, previous)))
        {
            var fallback = Template(_config.GetCVar(ApartmentCVars.DefaultTemplate));
            if (!Available(fallback) || fallback.ExistingOnly || fallback.GrantOnly || fallback.Price != 0) throw new InvalidOperationException("Default apartment must be available and free.");
            saved = Store.Select(owner.UserId, fallback);
            _numbers.Rotate(owner.UserId);
        }
        return saved;
    }
    private void RefreshSelectedInstance(NetUserId owner)
    {
        var saved = SelectedLayout(owner);
        if (saved == null) return;
        _templates[owner] = saved.Template;
        if (!_instances.TryGetValue(owner, out var instance) || instance.Template.ID == saved.Template) return;
        _instances.Remove(owner);
        if (Visitors(instance).Length > 0 || HasComp<ApartmentElevatorReservedComponent>(instance.Grid)) _retiring.Add(instance);
        else
        {
            // Maintenance persists and retires it asynchronously, even if a different template is selected now.
            _retiring.Add(instance);
        }
    }
    private async void OpenShop(ApartmentShopRequest ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!CanManage(session) || !_shopping.Add(session.UserId)) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shopWrites.Add(session.UserId, completion);
        try { await _economy.Current(session); if (CanManage(session)) PublishShop(session); }
        catch (Exception e) { Log.Warning($"Apartment shop load failed: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(e)}"); }
        finally { _shopping.Remove(session.UserId); _shopWrites.Remove(session.UserId); completion.SetResult(); }
    }
    private void PublishShop(ICommonSession session, string message = "")
    {
        var account = _economy.Cached(session.UserId);
        var selected = SelectedLayout(session.UserId)?.Template ?? _config.GetCVar(ApartmentCVars.DefaultTemplate);
        var token = Guid.NewGuid(); _shopTokens[session.UserId] = token;
        var popularity = Store.Popularity();
        var entries = EffectiveTemplates().Where(p => CanSelectTemplate(session.UserId, p)).OrderBy(p => p.Price).ThenBy(p => p.ID)
            .Select(p => new ApartmentShopEntry { Id = p.ID, Name = CatalogText(p.Name), Price = p.Price,
                Description = p.Description.Length == 0 ? "" : CatalogText(p.Description), Category = p.Category,
                Width = p.Width, Height = p.Height, Popularity = popularity.GetValueOrDefault(p.ID),
                Owned = p.Price == 0 || OwnsTemplate(session.UserId, p), Selected = selected == p.ID }).ToList();
        var legacy = _visits.TryGetValue(session.UserId, out var visit) && visit.Apartment.Template.Map == null;
        RaiseNetworkEvent(new ApartmentShopState(token, entries, Number(session.UserId), InLobby(session), legacy, message,
            furniture: ShopItems(), balance: account?.Balance ?? -1, pendingItemOrder: Store.PendingItemOrder(session.UserId.UserId)?.Id ?? Guid.Empty), session);
    }
    private async void ShopAction(ApartmentShopAction ev, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (!_shopTokens.TryGetValue(session.UserId, out var token) || token != ev.Token) return;
        if (ev.Action == "close") { _shopTokens.Remove(session.UserId); return; }
        if (ev.Action == "preview") { PreviewShop(session, ev); return; }
        if (ev.Action == "gallery") { Gallery(session, ev); return; }
        if (!CanManage(session) || !_shopping.Add(session.UserId)) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shopWrites.Add(session.UserId, completion);
        try
        {
            if (ev.Action is "buyItem" or "retryItem")
            {
                await BuyItem(session, ev);
                return;
            }
            if (ev.Action == "legacyExit")
            {
                if (_visits.TryGetValue(session.UserId, out var old) && old.Apartment.Template.Map == null)
                    EntityManager.System<ApartmentTravelSystem>().ReturnLegacy(session);
                return;
            }
            if (ev.Action == "edit")
            {
                if (InLobby(session)) OpenLobbyEditor(session); else OpenEditor(session);
                return;
            }
            if (ev.Action != "select" || ev.Template is not { Length: > 0 and <= 128 } || !TryTemplate(ev.Template, out var template) || !CanSelectTemplate(session.UserId, template)) return;
            EnsureMaps();
            var validation = CreateFresh(session.UserId, template.ID, true);
            Del(validation.Grid);
            if (!Store.Owned(session.UserId.UserId, template.ID))
            {
                var purchase = await Store.BeginPurchaseAsync(session.UserId.UserId, template.ID, template.Price);
                if (purchase.Price > 0)
                {
                    var bought = await _economyDatabase.PurchaseEconomyAsync(session.UserId, new Content.Server.Database.LagoonEconomyPurchase(
                        "apartment:" + purchase.Operation, "apartment", template.ID, purchase.Price, _economy.ExternalTier(session)));
                        _economy.Remember(session, bought); _coins.NotifyEconomyOperation(session.UserId, bought, "Квартира: " + CatalogText(template.Name));
                }
                await Store.GrantAsync(session.UserId.UserId, template.ID);
            }
            if (!CanManage(session) || _shopTokens.GetValueOrDefault(session.UserId) != ev.Token) return;
            var before = SelectedLayout(session.UserId)?.Template ?? _config.GetCVar(ApartmentCVars.DefaultTemplate);
            await Store.SelectAsync(session.UserId.UserId, template);
            _templates[session.UserId] = template.ID;
            if (before != template.ID) _numbers.Rotate(session.UserId.UserId);
            _editors.Remove(session.UserId); _lobbyEditors.Remove(session.UserId);
            Result(session, true, "Шаблон выбран.", -1);
            PublishShop(session, InLobby(session) ? "Шаблон выбран. Можно изменить обстановку до входа в раунд."
                : $"Шаблон выбран. Спуститесь на остановку и введите новый номер: {Number(session.UserId)}.");
        }
        catch (Content.Server.Database.InsufficientLagoonCoinsException) { if (CanManage(session) && _shopTokens.GetValueOrDefault(session.UserId) == ev.Token) PublishShop(session, "Недостаточно Lagoon Coin."); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or OverflowException)
        {
            Log.Warning($"Apartment shop operation rejected for {session.UserId}: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(e)}");
            if (CanManage(session) && _shopTokens.GetValueOrDefault(session.UserId) == ev.Token)
                PublishShop(session, ev.Action is "buyItem" or "retryItem" ? "Покупка не завершена. Проверьте цену и завершите ожидающую доставку, если она есть." : "Операция не завершена. Повторите запрос.");
        }
        catch (Exception e) { Log.Error($"Apartment shop operation failed for {session.UserId}: {e}"); if (CanManage(session) && _shopTokens.GetValueOrDefault(session.UserId) == ev.Token) PublishShop(session,
            ev.Action is "buyItem" or "retryItem" ? "Покупка не завершена. Если доступно, нажмите «Завершить доставку»; повторного списания не будет."
                : "Операция не завершена. Повторите запрос; повторного списания за этот шаблон не будет."); }
        finally { _shopping.Remove(session.UserId); _shopWrites.Remove(session.UserId); completion.SetResult(); }
    }
    private void OpenLobbyEditor(ICommonSession session)
    {
        if (!InLobby(session)) return;
        var instance = PrepareElevatorApartment(session.UserId);
        RegisterMapFurniture(instance);
        if (!PrepareSharedStorage(session, instance)) return;
        var token = Guid.NewGuid(); _editors[session.UserId] = token; _lobbyEditors[session.UserId] = instance;
        RaiseNetworkEvent(new ApartmentEditorEvent(GetNetEntity(instance.Grid), instance.Template.ID, instance.Delta.Revision, token,
            CurrentLayout(instance), new(), CaptureRoom(instance), Number(session.UserId), EditableMapFurniture(instance).ToList(), true, _economy.Cached(session.UserId)?.State.Furniture.ToArray(), StoredFurniture(instance), LiveCatalog(instance.Template)), session);
    }
}
