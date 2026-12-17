using Content.Client.UserInterface.Fragments;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using JetBrains.Annotations;
using Robust.Client.GameObjects;
using Robust.Client.UserInterface;

namespace Content.Client.Mech.Ui;

[UsedImplicitly]
public sealed class MechBoundUserInterface : BoundUserInterface
{
    [ViewVariables]
    private MechMenu? _menu;
    private MechBoundUiState? _equipmentState;
    private readonly Dictionary<EntityUid, UIFragment> _fragments = new();

    public MechBoundUserInterface(EntityUid owner, Enum uiKey) : base(owner, uiKey)
    {
    }

    protected override void Open()
    {
        base.Open();

        _menu = this.CreateWindowCenteredLeft<MechMenu>();
        _menu.SetEntity(Owner, CreateEquipmentFragment);
        _menu.OnShieldSet += enabled => SendMessage(new MechShieldSetMessage(enabled));
        _menu.OnEquipmentRemoved += uid => _fragments.Remove(uid);

        _menu.OnRemoveButtonPressed += uid =>
        {
            SendMessage(new MechEquipmentRemoveMessage(EntMan.GetNetEntity(uid)));
        };
        _menu.OnSelectButtonPressed += uid =>
        {
            SendMessage(new MechEquipmentSelectMessage(EntMan.GetNetEntity(uid)));
        };
    }

    protected override void UpdateState(BoundUserInterfaceState state)
    {
        base.UpdateState(state);

        if (state is not MechBoundUiState msg)
            return;
        _equipmentState = msg;
        foreach (var (netUid, equipmentState) in msg.EquipmentStates)
        {
            if (EntMan.TryGetEntity(netUid, out var uid) && _fragments.TryGetValue(uid.Value, out var fragment))
                fragment.UpdateState(equipmentState);
        }
    }

    private Control? CreateEquipmentFragment(EntityUid uid)
    {
        var fragment = EntMan.GetComponentOrNull<UIFragmentComponent>(uid)?.Ui;
        if (fragment == null)
            return null;

        var netUid = EntMan.GetNetEntity(uid);
        fragment.Setup(this, uid);
        _fragments[uid] = fragment;
        if (_equipmentState?.EquipmentStates.TryGetValue(netUid, out var state) == true)
            fragment.UpdateState(state);
        return fragment.GetUIFragmentRoot();
    }
}

