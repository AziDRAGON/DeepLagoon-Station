using Content.Shared.SprayPainter;

namespace Content.Server.SprayPainter;

/// <summary>Only the finish is persistent. Appearance also contains transient states such as open and locked.</summary>
[RegisterComponent]
public sealed partial class StoragePaintComponent : Component
{
    [DataField] public Color Color = Color.White;
    [DataField] public CratePaintStyle? Crate;
    [DataField] public LockerPaintStyle? Locker;
}
