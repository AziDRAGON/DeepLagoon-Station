using Content.Client._DeepLagoon.WebUI;
using Robust.Shared.Localization;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    internal sealed record SlotPickerRequest(int Id, int Draft, string Target, bool Hand, int Revision = 0)
    {
        public static SlotPickerRequest? Open(TguiActionData args, int draft)
        {
            if (!args.TryInt("request", out var id) || id <= 0 ||
                !args.TryInt("draftId", out var requested) || requested != draft ||
                args.String("target") is not { Length: > 0 } target ||
                !bool.TryParse(args.String("hand"), out var hand))
                return null;
            return new SlotPickerRequest(id, draft, target, hand);
        }

        public bool Accepts(TguiActionData args, int draft) =>
            draft == Draft && args.TryInt("draftId", out var requested) && requested == Draft &&
            args.TryInt("request", out var id) && id == Id &&
            args.TryInt("revision", out var revision) && revision == Revision &&
            (Hand ? args.String("kind") == "hand" : args.String("kind") is "job" or "personal");
    }

    private SlotPickerRequest? _picker;
    private SlotPreview? _pickerPreview;
    private TguiData? _pickerFields;

    private void ClearSlotPicker()
    {
        _picker = null;
        _pickerPreview = null;
        _pickerFields = null;
    }

    // Keep the published tab intact. Only rebuild a list when the player opens
    // a slot or the character, job or access conditions actually change.
    private TguiData WithSlotPicker(TguiData state)
    {
        if (_picker is { } picker && (_pickerFields == null || !ReferenceEquals(_pickerPreview, _slotPreview)))
        {
            if (_pickerFields != null)
                _picker = picker = picker with { Revision = picker.Revision + 1 };
            _pickerPreview = _slotPreview;
            var reply = new TguiData().Number("request", picker.Id).Number("revision", picker.Revision)
                .String("target", picker.Target).Bool("hand", picker.Hand);
            RefreshPersonalLoadouts();
            if (_slotPreview == null || !_personalLoadoutEditor.AddPickerChoices(reply, PreviewDummy, picker.Target, picker.Hand))
                reply.String("error", Loc.GetString("dl-character-editor-quick-unavailable"));
            else if (picker.Revision > 0)
                reply.String("error", Loc.GetString("dl-character-editor-quick-failed"));
            _pickerFields = new TguiData().Object("quickPicker", reply);
        }

        if (_tguiSlotsOpen && _pickerFields != null)
        {
            state = state.Snapshot();
            state.Include(_pickerFields);
        }
        return state;
    }

    private bool PickerPreviewCurrent() => CanReuseSlotPreview() && !_previewRequirementsChanged
        && !_personalLoadoutEditor.PreviewSettingsChanged() && ReferenceEquals(_publishedTguiProfile, Profile);

    private bool HandleSlotPicker(string action, TguiActionData args)
    {
        if (!_tguiSlotsOpen || _profileWeb == null || _tguiMode == "native")
            return false;

        if (action == "preview-choices")
        {
            if (SlotPickerRequest.Open(args, _draftId) is not { } opened)
                return false;
            ClearSlotPicker();
            _picker = opened;
        }
        else
        {
            if (_picker is not { } picker || !args.TryInt("request", out var request) || request != picker.Id)
                return false;
            if (action == "preview-choices-close")
                ClearSlotPicker();
            else
            {
                if (picker.Accepts(args, _draftId) && ReferenceEquals(_pickerPreview, _slotPreview)
                    && PickerPreviewCurrent() && !_personalLoadoutEditor.AccessSettingsChanged())
                {
                    RefreshPersonalLoadouts();
                    if (_personalLoadoutEditor.EquipPickerChoice(PreviewDummy, picker.Target, picker.Hand, args))
                    {
                        ClearSlotPicker();
                        _pickerFields = new TguiData().Object("quickPicker",
                            new TguiData().Number("request", picker.Id).Bool("applied", true));
                        PublishTguiProfile();
                        return true;
                    }
                }
                // Refused or stale input gets fresh choices, never a second toggle.
                _picker = picker with { Revision = picker.Revision + 1 };
                _pickerFields = null;
            }
        }

        if (!_tguiPublishPending && _publishedEditorState != null && PickerPreviewCurrent())
            PublishEditorState(_publishedEditorState);
        else
            PublishTguiProfile();
        return true;
    }
}
