using System.Linq;
using Content.Client._DeepLagoon.Tattoos;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared.Humanoid;
using Robust.Client.GameObjects;
using Robust.Shared.Graphics.RSI;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    private string _hairPreviewKey = "";
    private string _hairPreviewImage = "";
    private string _hairPreviewSide = "";
    private string _hairPreviewBack = "";
    private string? _profilePortrait;

    // The switcher represents the selected profile, not every intermediate edit.
    // Render just its portrait once, after the preview entity is ready.
    private string ProfilePortrait()
    {
        if (_profilePortrait != null) return _profilePortrait;
        if (Profile == null || !_entManager.TryGetComponent<HumanoidAppearanceComponent>(PreviewDummy, out var humanoid))
            return "";

        var parts = new[] { HumanoidVisualLayers.Head, HumanoidVisualLayers.Eyes, HumanoidVisualLayers.Snout,
            HumanoidVisualLayers.HeadTop, HumanoidVisualLayers.HeadSide, HumanoidVisualLayers.Hair,
            HumanoidVisualLayers.FacialHair, HumanoidVisualLayers.Chest };
        // A helmet can hide hair or ears without being part of the portrait itself.
        var covered = parts.Any(humanoid.HiddenLayers.ContainsKey);
        var source = covered
            ? _controller.LoadProfileEntity(CharacterDraftHistory.CopyProfile(Profile), null, false)
            : PreviewDummy;
        try
        {
            if (!_entManager.TryGetComponent<SpriteComponent>(source, out var sprite)
                || !_entManager.TryGetComponent<HumanoidAppearanceComponent>(source, out var appearance)
                || !TattooBodyPreview.TrySource(appearance, sprite, _prototypeManager, HumanoidVisualLayers.Head, out var anchor))
                return "";

            var layers = PortraitLayers(source, parts, appearance, sprite);
            using var portrait = TattooBodyPreview.RenderLayers(sprite, anchor, layers, 0);
            return _profilePortrait = TattooSpriteFrames.Png(portrait);
        }
        finally
        {
            if (covered)
                _entManager.DeleteEntity(source);
        }
    }

    private int[] PortraitLayers(EntityUid source, HumanoidVisualLayers[] parts,
        HumanoidAppearanceComponent humanoid, SpriteComponent sprite)
    {
        var sprites = _entManager.System<SpriteSystem>();
        var indices = new HashSet<int>();
        foreach (var part in parts)
        {
            indices.UnionWith(TattooBodyPreview.MarkingLayers(humanoid, sprite, _prototypeManager, part));
            if (sprites.LayerMapTryGet((source, sprite), part, out var index, false))
                indices.Add(index);
        }
        return indices.Where(index => sprite[index].Visible).Order().ToArray();
    }

    private void AddHairPreviews(TguiData data)
    {
        if (!_entManager.TryGetComponent<SpriteComponent>(PreviewDummy, out var sprite)
            || !_entManager.TryGetComponent<HumanoidAppearanceComponent>(PreviewDummy, out var humanoid)
            || !TattooBodyPreview.TrySource(humanoid, sprite, _prototypeManager, HumanoidVisualLayers.Head, out var anchor))
            return;

        var parts = new[] { HumanoidVisualLayers.Head, HumanoidVisualLayers.Eyes, HumanoidVisualLayers.Snout,
            HumanoidVisualLayers.HeadTop, HumanoidVisualLayers.HeadSide };
        var indices = PortraitLayers(PreviewDummy, parts, humanoid, sprite);
        var key = TattooBodyPreview.Key(sprite, indices, 0, animation: false);
        if (key != _hairPreviewKey)
        {
            string Render(RsiDirection direction)
            {
                using var image = TattooBodyPreview.RenderLayers(sprite, anchor, indices, (int) direction);
                return TattooSpriteFrames.Png(image);
            }
            _hairPreviewImage = Render(RsiDirection.South);
            _hairPreviewSide = Render(RsiDirection.East);
            _hairPreviewBack = Render(RsiDirection.North);
            _hairPreviewKey = key;
        }

        data.String("hairPreviewImage", _hairPreviewImage)
            .String("hairPreviewSide", _hairPreviewSide)
            .String("hairPreviewBack", _hairPreviewBack);
    }
}
