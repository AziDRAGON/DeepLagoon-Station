using Content.Shared.DoAfter;
using Robust.Shared.Serialization;
using Content.Shared.Decals;
using Robust.Shared.Map;

namespace Content.Shared.SprayPainter;

[Serializable, NetSerializable]
public enum SprayPainterMode : byte
{
    Airlocks,
    Pipes,
    Decals,
    Crates,
    Lockers,
}

[Serializable, NetSerializable]
public enum CratePaintStyle : byte
{
    Original,
    Generic,
    Plastic,
    Wood,
    Medical,
    Engineering,
    Electrical,
    Hydroponics,
    Science,
    Surgery,
    Military,
    Secure,
    SecureMedical,
    SecureEngineering,
    SecureScience,
    SecureChemistry,
    SecureHydroponics,
    SecureSecurity,
    SecureWeapons,
    SecureCommand,
    SecurePrivate,
}

[Serializable, NetSerializable]
public enum LockerPaintStyle : byte
{
    Original,
    Tactical,
    Security,
    Medical,
    Engineering,
    Science,
    Cargo,
    Hydroponics,
    Atmospherics,
    Mining,
    Command,
    Secure,
    Chemistry,
    Paramedic,
    Quartermaster,
    ChiefEngineer,
    Warden,
    Tools,
    Radiation,
    Emergency,
    Nitrogen,
    Fire,
    Bomb,
    Bio,
    Virology,
    Blue,
    Green,
    Red,
    WallGeneric,
    WallEmergency,
    WallFire,
    WallAtmospherics,
    WallBlue,
    WallGreen,
    WallOrange,
    WallPink,
    WallNitrogen,
    WallMixedGas,
    WallMedical,
    WallChemistry,
}

public enum StoragePaintGroup : byte
{
    Regular,
    Secure,
    Wall,
    SecureWall,
}

public static class StoragePaintGroups
{
    public static StoragePaintGroup Group(this CratePaintStyle style) =>
        style >= CratePaintStyle.Secure ? StoragePaintGroup.Secure : StoragePaintGroup.Regular;

    public static StoragePaintGroup Group(this LockerPaintStyle style) => style switch
    {
        >= LockerPaintStyle.WallMedical => StoragePaintGroup.SecureWall,
        >= LockerPaintStyle.WallGeneric => StoragePaintGroup.Wall,
        >= LockerPaintStyle.Tools or LockerPaintStyle.Original => StoragePaintGroup.Regular,
        _ => StoragePaintGroup.Secure,
    };
}

[Serializable, NetSerializable]
public sealed class SprayPainterEraserMessage(bool enabled) : BoundUserInterfaceMessage
{
    public readonly bool Enabled = enabled;
}

[Serializable, NetSerializable]
public sealed class SprayPainterModeMessage(SprayPainterMode mode) : BoundUserInterfaceMessage
{
    public readonly SprayPainterMode Mode = mode;
}

[Serializable, NetSerializable]
public sealed partial class SprayPainterStorageDoAfterEvent : DoAfterEvent
{
    [DataField] public Color Color;
    [DataField] public SprayPainterMode Mode;
    [DataField] public byte Style;

    public SprayPainterStorageDoAfterEvent(Color color, SprayPainterMode mode, byte style)
        => (Color, Mode, Style) = (color, mode, style);

    public override DoAfterEvent Clone() => this;
}

[Serializable, NetSerializable]
public sealed class SprayPainterCustomColorMessage(Color color) : BoundUserInterfaceMessage
{
    public readonly Color Color = color;
}

[Serializable, NetSerializable]
public sealed class SprayPainterDecalSettingsMessage(Decal decal, bool snap) : BoundUserInterfaceMessage
{
    public readonly Decal Decal = decal;
    public readonly bool Snap = snap;
}

[Serializable, NetSerializable]
public sealed class SprayPainterPlaceDecalMessage(NetCoordinates coordinates, Decal decal) : BoundUserInterfaceMessage
{
    public readonly NetCoordinates Coordinates = coordinates;
    public readonly Decal Decal = decal;
}

[Serializable, NetSerializable]
public enum SprayPainterUiKey
{
    Key,
}

[Serializable, NetSerializable]
public sealed class SprayPainterSpritePickedMessage : BoundUserInterfaceMessage
{
    public readonly int Index;

    public SprayPainterSpritePickedMessage(int index)
    {
        Index = index;
    }
}

[Serializable, NetSerializable]
public sealed class SprayPainterColorPickedMessage : BoundUserInterfaceMessage
{
    public readonly string? Key;

    public SprayPainterColorPickedMessage(string? key)
    {
        Key = key;
    }
}

[Serializable, NetSerializable]
public sealed partial class SprayPainterDoorDoAfterEvent : DoAfterEvent
{
    /// <summary>
    /// New base sprite, or null to tint the existing docking port.
    /// </summary>
    [DataField]
    public string? Sprite;

    /// <summary>
    /// Department id to set for the door, if the style has one.
    /// </summary>
    [DataField]
    public string? Department;

    [DataField]
    public Color Color = Color.White;

    public SprayPainterDoorDoAfterEvent(string? sprite, string? department, Color color)
    {
        Sprite = sprite;
        Department = department;
        Color = color;
    }

    public override DoAfterEvent Clone() => this;
}

[Serializable, NetSerializable]
public sealed partial class SprayPainterPipeDoAfterEvent : DoAfterEvent
{
    /// <summary>
    /// Color of the pipe to set.
    /// </summary>
    [DataField]
    public Color Color;

    public SprayPainterPipeDoAfterEvent(Color color)
    {
        Color = color;
    }

    public override DoAfterEvent Clone() => this;
}
