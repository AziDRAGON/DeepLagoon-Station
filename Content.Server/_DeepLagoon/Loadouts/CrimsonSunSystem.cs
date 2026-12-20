using Content.Server.Popups;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Actions;
using Content.Shared.Examine;
using Content.Shared.Hands.EntitySystems;

namespace Content.Server._DeepLagoon.Loadouts;

[RegisterComponent]
public sealed partial class CrimsonSunComponent : Component
{
    // Runtime links never travel with a serialized or copied blade.
    public EntityUid? Action;
}

[RegisterComponent, UnsavedComponent]
public sealed partial class CrimsonSunLinkComponent : Component
{
    public EntityUid Character;
    public EntityUid Blade;
}

public sealed partial class CrimsonSunSystem : EntitySystem
{
    [Dependency] private PersonalLoadoutSystem _loadouts = default!;
    [Dependency] private SharedActionsSystem _actions = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private PopupSystem _popup = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<CrimsonSunComponent, PrivateLoadoutIssuedEvent>(OnIssued);
        SubscribeLocalEvent<CrimsonSunComponent, EntityTerminatingEvent>(OnBladeDeleted);
        SubscribeLocalEvent<CrimsonSunComponent, ExaminedEvent>(OnExamine);
        SubscribeLocalEvent<CrimsonSunLinkComponent, RecallCrimsonSunEvent>(OnRecall);
    }

    private void OnIssued(Entity<CrimsonSunComponent> blade, ref PrivateLoadoutIssuedEvent args)
    {
        _loadouts.MarkIssuedThisRound(args.User, args.Loadout);
        if (_actions.AddAction(args.Character, "DLActionRecallCrimsonSun") is not { } action)
            return;

        blade.Comp.Action = action;
        var link = AddComp<CrimsonSunLinkComponent>(action);
        link.Character = args.Character;
        link.Blade = blade.Owner;
    }

    private void OnBladeDeleted(Entity<CrimsonSunComponent> blade, ref EntityTerminatingEvent args)
    {
        if (blade.Comp.Action is { } action && !TerminatingOrDeleted(action) &&
            TryComp<CrimsonSunLinkComponent>(action, out var link) && !TerminatingOrDeleted(link.Character))
            _actions.RemoveAction(action);
    }

    private void OnExamine(Entity<CrimsonSunComponent> blade, ref ExaminedEvent args)
    {
        if (args.IsInDetailsRange)
            args.PushText(Loc.GetString("dl-crimson-sun-lore"));
    }

    private void OnRecall(Entity<CrimsonSunLinkComponent> action, ref RecallCrimsonSunEvent args)
    {
        var user = args.Performer;
        var blade = action.Comp.Blade;
        if (args.Handled || user != action.Comp.Character || TerminatingOrDeleted(blade) || EntityManager.IsQueuedForDeletion(blade) ||
            !TryComp<CrimsonSunComponent>(blade, out var katana) || katana.Action != action.Owner)
            return;

        if (_hands.IsHolding(user, blade))
        {
            _popup.PopupEntity(Loc.GetString("dl-crimson-sun-held"), user, user);
            return;
        }
        if (!_hands.TryGetEmptyHand(user, out _))
        {
            _popup.PopupEntity(Loc.GetString("dl-crimson-sun-free-hand"), user, user);
            return;
        }
        if (!_hands.TryPickupAnyHand(user, blade, animate: false) || !_hands.IsHolding(user, blade))
        {
            _popup.PopupEntity(Loc.GetString("dl-crimson-sun-failed"), user, user);
            return;
        }

        // SharedActionsSystem starts the cooldown only for a handled action.
        args.Handled = true;
        _popup.PopupEntity(Loc.GetString("dl-crimson-sun-recalled"), user, user);
    }
}
