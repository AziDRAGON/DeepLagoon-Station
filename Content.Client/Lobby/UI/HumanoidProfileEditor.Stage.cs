using System.Numerics;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Humanoid;
using Content.Shared.Humanoid;
using Content.Shared.Preferences;
using Robust.Client.UserInterface;
using Robust.Shared.GameObjects;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    private CharacterPreviewSpriteView? _originalView;
    private EntityUid _originalDoll;
    private EntityUid _faceDoll;
    private EntityUid _stageSource;
    private HumanoidCharacterProfile? _faceProfile;
    private bool _showOriginal;
    private bool _compareDraft;
    private bool _uncoverFace;

    private bool HasFaceEquipment() => ShowClothes.Pressed && _entManager.EntityExists(PreviewDummy)
        && _controller.HasFaceEquipment(PreviewDummy);

    private bool ArrangeStage(TguiActionData args)
    {
        if (_tguiHost == null || !args.TryFloat("x", out var x) || !args.TryFloat("y", out var y)
            || !args.TryFloat("width", out var w) || !args.TryFloat("height", out var h)
            || !(x >= 0 && y >= 0 && w > 0 && h > 0 && x + w < 32768 && y + h < 32768))
            return false;

        var sideBySide = args.TryFloat("originalX", out var left) && left >= 0 && left + w <= x + 1;
        if (sideBySide)
            _originalView ??= new CharacterPreviewSpriteView { MouseFilter = MouseFilterMode.Ignore };
        _compareDraft = sideBySide;
        _showOriginal = !sideBySide && args.String("before") == "true";
        _uncoverFace = !sideBySide && args.String("face") == "true";
        _tguiHost.SetPreviewBounds(new Vector2(x, y), new Vector2(w, h),
            args.String("zoom") == "true" && !sideBySide, new Vector2(left, y), sideBySide ? _originalView : null);
        RefreshStage();
        return true;
    }

    private void ClearStage()
    {
        _showOriginal = _compareDraft = _uncoverFace = false;
        _originalView?.SetEntity(null);
        ReleaseStageDolls();
        if (_entManager.EntityExists(PreviewDummy))
            SpriteView.SetEntity(PreviewDummy);
    }

    private void ReleaseStageDolls()
    {
        if (_entManager.EntityExists(_originalDoll)) _entManager.DeleteEntity(_originalDoll);
        if (_entManager.EntityExists(_faceDoll)) _entManager.DeleteEntity(_faceDoll);
        _originalDoll = _faceDoll = _stageSource = EntityUid.Invalid;
        _faceProfile = null;
    }

    private void RefreshDoll(EntityUid doll, HumanoidCharacterProfile profile)
    {
        _entManager.System<HumanoidAppearanceSystem>().LoadProfile(doll, profile);
        ApplyPreviewArousal(doll);
        // Loading defaults does not reset a previous scale component on a reused doll.
        if (_entManager.HasComponent<Content.Shared.Sprite.ScaleVisualsComponent>(doll))
            _entManager.System<Robust.Client.GameObjects.AppearanceSystem>().SetData(doll,
                Content.Shared.Sprite.ScaleVisuals.Scale,
                new Vector2(profile.Appearance.Width, profile.Appearance.Height));
    }

    private void RefreshStage()
    {
        if (_tguiHost?.Parent == null || Profile == null || !_entManager.EntityExists(PreviewDummy))
            return;
        if (PreviewDummy != _stageSource)
        {
            ReleaseStageDolls();
            _stageSource = PreviewDummy;
        }

        // Only allocate extra dolls while a comparison or an unobstructed face is visible.
        var target = PreviewDummy;
        if ((_showOriginal || _compareDraft) && _draft.Original != null)
        {
            if (!_entManager.EntityExists(_originalDoll))
                _originalDoll = _controller.LoadProfileEntity(CharacterDraftHistory.CopyProfile(_draft.Original), JobOverride, ShowClothes.Pressed);
            if (_showOriginal)
                target = _originalDoll;
            if (_compareDraft && _originalView != null)
            {
                if (_originalView.Entity?.Owner != _originalDoll) _originalView.SetEntity(_originalDoll);
                _originalView.OverrideDirection = _previewRotation;
            }
        }
        else if (_entManager.EntityExists(_originalDoll))
        {
            _originalView?.SetEntity(null);
            _entManager.DeleteEntity(_originalDoll);
            _originalDoll = EntityUid.Invalid;
        }

        if (_uncoverFace && !_showOriginal && HasFaceEquipment())
        {
            if (!_entManager.EntityExists(_faceDoll))
            {
                _faceDoll = _controller.LoadProfileEntity(CharacterDraftHistory.CopyProfile(Profile), JobOverride, true);
                _controller.UncoverPreviewFace(_faceDoll);
                ApplyPreviewArousal(_faceDoll);
                _faceProfile = Profile;
            }
            else if (!ReferenceEquals(_faceProfile, Profile))
            {
                RefreshDoll(_faceDoll, Profile);
                _faceProfile = Profile;
            }
            target = _faceDoll;
        }
        else if (_entManager.EntityExists(_faceDoll))
        {
            _entManager.DeleteEntity(_faceDoll);
            _faceDoll = EntityUid.Invalid;
            _faceProfile = null;
        }
        if (SpriteView.Entity?.Owner != target)
            SpriteView.SetEntity(target);
    }
}
