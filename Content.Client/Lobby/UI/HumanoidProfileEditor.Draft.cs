using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared._DeepLagoon.BodyCustomization;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Preferences;
using Content.Shared.Traits;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    private readonly CharacterDraftHistory _draft = new();
    private readonly List<TguiData> _draftChanges = new();
    private bool AllowDraftTattoos => !_requirements.TattoosBanned &&
        _cfgManager.GetCVar(Content.Shared._DeepLagoon.Tattoos.TattooCVars.Enabled);
    private HumanoidCharacterProfile? _observedProfile;
    private int _draftId;
    private int? _pendingSlot;

    internal bool UnfinishedDrawing { get; private set; }

    public bool CanSaveDraft => IsDirty && !UnfinishedDrawing && !_tattooFileBusy && Profile != null &&
        TraitSelection.Evaluate(Profile, _prototypeManager, _cfgManager, TraitSelection.PreferredJob(Profile)).Valid;

    private bool NavigateSetup(string action, TguiActionData args)
    {
        if (action == "cancel-switch")
        {
            _pendingSlot = null;
            return true;
        }
        // A close click can arrive before the separate drawing notification.
        if (action == "close" && args.TryInt("draftId", out var draft))
        {
            if (draft != _draftId) return false;
            if (_tguiMode == "markings" && args.String("drawing") == "true")
                UnfinishedDrawing = true;
        }
        if (action != "select") return SetupAction?.Invoke(action, args) ?? false;
        if (_tattooFileBusy || !args.TryInt("slot", out var slot) ||
            _preferencesManager.Preferences?.Characters.ContainsKey(slot) != true) return false;
        if (slot == CharacterSlot) return true;
        if (IsDirty || UnfinishedDrawing)
        {
            // Validate against the client draft after any last input blur, not the last published UI state.
            var resolution = args.String("resolution");
            if (_pendingSlot != slot || resolution is not ("save" or "discard"))
            {
                _pendingSlot = slot;
                return true;
            }
            if (resolution == "save")
            {
                if (!CanSaveDraft) return false;
                Save?.Invoke();
                if (IsDirty) return false;
            }
        }
        _pendingSlot = null;
        return SetupAction?.Invoke("select", args) ?? false;
    }

    internal bool TryRefreshServerFields()
    {
        if (Profile == null || !_draft.TryRefreshServerFields(CharacterSlot, _preferencesManager.Preferences, Profile, out var updated))
            return false;

        if (ReferenceEquals(Profile, updated))
            return true;

        if (ReferenceEquals(_observedProfile, Profile))
            _observedProfile = updated;
        var balanceChanged = Profile.BankBalance != updated.BankBalance;
        Profile = updated;
        _slotPreview = null;
        if (balanceChanged && ShowClothes.Pressed)
            ReloadPreview();
        else
        {
            // A later equipment action can return a complete profile, including its portrait.
            RefreshPersonalLoadouts();
            SetDirty();
        }
        DescribeDraft();
        PublishTguiProfile();
        return true;
    }

    private void StartDraft(HumanoidCharacterProfile? source)
    {
        ClearStage();
        _tguiSlotsOpen = false;
        ClearSlotPicker();
        _slotPreview = null;
        _publishedEditorState = null;
        _pendingSlot = null;
        UnfinishedDrawing = false;
        _tattooStatus = "";
        _profilePortrait = null;
        _draftId++;
        _draftChanges.Clear();
        _observedProfile = Profile;
        _draft.Start(Profile, _combineMarkings, source);
    }

    private void TrackDraft(string? action = null)
    {
        if (Profile == null || ReferenceEquals(Profile, _observedProfile))
            return;

        _observedProfile = Profile;
        var group = action is "flavor" or "ooc" or "height" or "width" ? action : null;
        if (!_draft.Record(Profile, _combineMarkings, group))
            return;

        DescribeDraft();
        if (action != null) PublishTguiProfile();
    }

    private bool MoveDraft(bool forward)
    {
        if (UnfinishedDrawing || _tattooFileBusy || Profile == null || _draft.Move(forward, AllowDraftTattoos) is not { } target)
            return false;

        _combineMarkings = target.Combined;
        BindProfile(target.Profile, CharacterSlot, keepDraft: true);
        _observedProfile = Profile;
        SetDirty();
        DescribeDraft();
        PublishTguiProfile();
        return true;
    }

    private void DescribeDraft()
    {
        _draftChanges.Clear();
        if (_draft.Original is not { } a || Profile is not { } b || CharacterDraftHistory.SameProfile(a, b))
            return;
        void Add(string label, string before = "", string after = "") =>
            _draftChanges.Add(new TguiData().String("label", label).String("before", before).String("after", after));
        void Compare(string label, string before, string after)
        {
            if (before != after) Add(label, before, after);
        }

        Compare("Имя", a.Name, b.Name);
        Compare("Возраст", a.Age.ToString(), b.Age.ToString());
        Compare("Название расы", a.CustomSpeciesName, b.CustomSpeciesName);
        if (a.Species != b.Species) Add("Раса");
        if (a.Sex != b.Sex) Add("Пол");
        if (a.Gender != b.Gender) Add("Местоимения");
        if (a.SpawnPriority != b.SpawnPriority) Add("Место появления");
        if (a.Company != b.Company) Add("Компания");
        if (a.FlavorText != b.FlavorText) Add("Описание персонажа");
        if (a.OocNotes != b.OocNotes) Add("OOC заметки");
        if (a.SpeechBarks != b.SpeechBarks) Add("Голос");
        if (a.ERPConsent != b.ERPConsent || a.NonConConsent != b.NonConConsent ||
            a.VoreConsent != b.VoreConsent || a.ArousalPreferences != b.ArousalPreferences)
            Add("Взаимодействия и физиология");
        if (!a.JobPriorities.SequenceEqual(b.JobPriorities) || a.PreferenceUnavailable != b.PreferenceUnavailable)
            Add("Профессии");
        if (!a.TraitPreferences.SequenceEqual(b.TraitPreferences)) Add("Черты");
        if (a.Loadouts.Count != b.Loadouts.Count || a.Loadouts.Any(pair =>
                !b.Loadouts.TryGetValue(pair.Key, out var role) || !pair.Value.Equals(role)))
            Add("Снаряжение");
        var old = a.Appearance;
        var current = b.Appearance;
        Compare("Цвет волос", old.HairColor.ToHexNoAlpha(), current.HairColor.ToHexNoAlpha());
        Compare("Цвет бороды", old.FacialHairColor.ToHexNoAlpha(), current.FacialHairColor.ToHexNoAlpha());
        Compare("Цвет глаз", old.EyeColor.ToHexNoAlpha(), current.EyeColor.ToHexNoAlpha());
        Compare("Цвет кожи", old.SkinColor.ToHexNoAlpha(), current.SkinColor.ToHexNoAlpha());
        Compare("Цвет крови", a.BloodColor, b.BloodColor);
        Compare("Рост", old.Height.ToString("P0"), current.Height.ToString("P0"));
        Compare("Ширина", old.Width.ToString("P0"), current.Width.ToString("P0"));
        string Style(string id) => id == HairStyles.DefaultHairStyle ? "Без волос"
            : id == HairStyles.DefaultFacialHairStyle ? "Без бороды" : Loc.GetString($"marking-{id}");
        if (old.HairStyleId != current.HairStyleId)
            Compare("Причёска", Style(old.HairStyleId), Style(current.HairStyleId));
        if (old.FacialHairStyleId != current.FacialHairStyleId)
            Compare("Борода и усы", Style(old.FacialHairStyleId), Style(current.FacialHairStyleId));
        if (!old.Markings.SequenceEqual(current.Markings)) Add("Особенности");
        if (old.Tattoos.Count != current.Tattoos.Count ||
            !old.Tattoos.Zip(current.Tattoos).All(pair => pair.First.ContentEquals(pair.Second))) Add("Татуировки");
        if (!BodyCustomizationCatalog.ContentEquals(old.BodyFeatures, current.BodyFeatures) || old.PlantigradeLegs != current.PlantigradeLegs)
            Add("Части тела");
        if (_draftChanges.Count == 0) Add("Параметры персонажа");
    }
}
