namespace Content.Server.Pinpointer;

[RegisterComponent]
public sealed partial class PinpointerDetectorComponent : Component
{
    [DataField]
    public float Range = 5f;
}
