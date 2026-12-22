namespace Content.Shared._DeepLagoon.InteractionPanel;

[RegisterComponent]
public sealed partial class InteractionPanelCoverageComponent : Component
{
    [DataField]
    public string[] Covers = [];

    /// <summary>Blocks direct access below the neck even when a feature is visible through clothing.</summary>
    [DataField]
    public bool CoversBody;

    /// <summary>A skirt leaves the lower body accessible unless another layer covers it.</summary>
    [DataField]
    public bool OpenHem;
}
