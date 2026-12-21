using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared.Paper;

[RegisterComponent, NetworkedComponent]
public sealed partial class PaperComponent : Component
{
    public override bool SessionSpecific => true;

    public PaperAction Mode;

    // A non-reader knows the sheet is written without receiving the text.
    public bool ContentHidden;
    public bool HasContent => ContentHidden || Content.Length != 0;

    [DataField("content")]
    public string Content { get; set; } = "";

    [DataField("contentSize")]
    public int ContentSize { get; set; } = 6000;

    [DataField("stampedBy")]
    public List<StampDisplayInfo> StampedBy { get; set; } = new();

    /// <summary>
    ///     Stamp to be displayed on the paper, state from bureaucracy.rsi
    /// </summary>
    [DataField("stampState")]
    public string? StampState { get; set; }

    [DataField]
    public bool EditingDisabled;

    /// <summary>
    /// Sound played after writing to the paper.
    /// </summary>
    [DataField("sound")]
    public SoundSpecifier? Sound { get; private set; } = new SoundCollectionSpecifier("PaperScribbles", AudioParams.Default.WithVariation(0.1f));

    // Frontier: 
    /// <summary>
    /// Sound played after writing to the paper.
    /// </summary>
    [DataField]
    public bool DestroyOnFax { get; private set; }

    [DataField]
    public string? DestroyMessage { get; private set; }
    // End Frontier

    [Serializable, NetSerializable]
    public sealed class PaperComponentState(PaperComponent paper, bool reading) : ComponentState
    {
        public readonly string? Text = paper.ContentHidden || !reading && paper.HasContent ? null : paper.Content;
        public readonly StampDisplayInfo[] StampedBy = paper.StampedBy.ToArray();
        public readonly string? StampState = paper.StampState;
        public readonly bool EditingDisabled = paper.EditingDisabled;
        public readonly PaperAction Mode = reading ? paper.Mode : PaperAction.Read;
    }

    [Serializable, NetSerializable]
    public sealed class PaperInputTextMessage : BoundUserInterfaceMessage
    {
        public readonly string Text;

        public PaperInputTextMessage(string text)
        {
            Text = text;
        }
    }

    [Serializable, NetSerializable]
    public enum PaperUiKey
    {
        Key
    }

    [Serializable, NetSerializable]
    public enum PaperAction
    {
        Read,
        Write,
    }

    [Serializable, NetSerializable]
    public enum PaperVisuals : byte
    {
        Status,
        Stamp
    }

    [Serializable, NetSerializable]
    public enum PaperStatus : byte
    {
        Blank,
        Written
    }
}
