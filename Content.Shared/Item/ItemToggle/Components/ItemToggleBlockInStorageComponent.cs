using Robust.Shared.GameStates;

namespace Content.Shared.Item.ItemToggle.Components;

/// <summary>
/// Prevents activation while stored or equipped, but permits use in hands and in the world.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class ItemToggleBlockInStorageComponent : Component;
