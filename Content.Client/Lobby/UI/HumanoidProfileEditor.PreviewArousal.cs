using System.Linq;
using Content.Client._DeepLagoon.BodyCustomization;
using Content.Shared.Humanoid;
using Robust.Shared.GameObjects;
using Robust.Client.GameObjects;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    private bool _previewGenitalAroused;
    private bool CanPreviewArousal => Profile?.Appearance.BodyFeatures.Any(feature => feature.Part == "penis" && feature.Enabled) == true;

    private void ApplyPreviewArousal()
    {
        ApplyPreviewArousal(PreviewDummy);
        if (_entManager.EntityExists(_faceDoll)) ApplyPreviewArousal(_faceDoll);
    }

    private void ApplyPreviewArousal(EntityUid doll)
    {
        if (!_entManager.TryGetComponent<HumanoidAppearanceComponent>(doll, out var humanoid)
            || !_entManager.TryGetComponent<SpriteComponent>(doll, out var sprite)) return;
        if (!CanPreviewArousal) _previewGenitalAroused = false;
        humanoid.GenitalAroused = _previewGenitalAroused;
        _entManager.System<BodyCustomizationVisualizerSystem>().Refresh(doll, humanoid, sprite);
    }
}
