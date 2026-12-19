using Content.Client.Shuttles.UI;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Item;
using Content.Shared.CombatMode;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using JetBrains.Annotations;
using Robust.Client.GameObjects;
using Robust.Client.UserInterface;
using Robust.Shared.Map;
using RadarConsoleWindow = Content.Client.Shuttles.UI.RadarConsoleWindow;

namespace Content.Client.Shuttles.BUI;

[UsedImplicitly]
public sealed class RadarConsoleBoundUserInterface : BoundUserInterface
{
    [ViewVariables]
    private RadarConsoleWindow? _window;

    public RadarConsoleBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();

        // Apply the handheld size before the window is positioned on screen.
        if (EntMan.HasComponent<MechRadarComponent>(Owner))
        {
            _window = this.CreateDisposableControl<MechRadarConsoleWindow>();
            _window.SetMechFireHandler(FireMechWeapon);
        }
        else
        {
            _window = this.CreateDisposableControl<RadarConsoleWindow>();
        }
        _window.SetHandheld(EntMan.HasComponent<ItemComponent>(Owner));
        _window.SetConsole(Owner);
        _window.OnClose += Close;
        var ui = EntMan.System<UserInterfaceSystem>();
        ui.RegisterControl(this, _window);
        if (ui.TryGetPosition(Owner, UiKey, out var position))
            _window.Open(position);
        else
            _window.OpenCentered();
    }

    private bool FireMechWeapon(EntityCoordinates coordinates, NetEntity? aimCandidate)
    {
        if (!EntMan.TryGetComponent<MechComponent>(Owner, out var mech) ||
            mech.CurrentSelectedEquipment is not { } equipment || !EntMan.HasComponent<GunComponent>(equipment) ||
            !coordinates.IsValid(EntMan) ||
            mech.PilotSlot.ContainedEntity is not { } pilot ||
            !EntMan.System<SharedCombatModeSystem>().IsInCombatMode(pilot))
            return false;

        var transform = EntMan.System<SharedTransformSystem>();
        var target = transform.ToCoordinates(transform.ToMapCoordinates(coordinates));
        SendMessage(new MechRadarFireMessage(EntMan.GetNetCoordinates(target), EntMan.GetNetEntity(equipment), aimCandidate));
        return true;
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);
        if (state is not NavBoundUserInterfaceState cState)
            return;

        _window?.UpdateState(cState.State);
    }
}
