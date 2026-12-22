using System.IO;
using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.UserInterface.Systems.Guidebook;
using Content.Shared._DeepLagoon.InteractionPanel;
using Content.Shared._Mono.Company;
using Content.Shared.Guidebook;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences;
using Content.Shared.Roles;
using Content.Shared.Traits;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.Utility;
using Robust.Shared.Enums;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Robust.Shared.Localization;
using Tattoo = Content.Shared._DeepLagoon.Tattoos.Tattoo;

namespace Content.Client.Lobby.UI;

public sealed partial class HumanoidProfileEditor
{
    public Func<TguiData>? SetupState;
    public Func<string, TguiActionData, bool>? SetupAction;
    public void RefreshTguiSetup() => PublishTguiProfile();

    private bool _previewRequirementsChanged;

    internal void RefreshTguiRequirements()
    {
        _personalLoadoutEditor.InvalidateTguiAvailability();
        if (!UsingNativeEditor)
        {
            _previewRequirementsChanged = true;
            PublishTguiProfile();
        }
    }

    internal bool UsingNativeEditor => _profileWeb?.UsingNative == true;
    internal event Action? EditorRendererChanged;
    private TguiPanel? _profileWeb;
    private TguiEditorHost? _tguiHost;
    private HumanoidCharacterProfile? _publishedTguiProfile;
    private bool _publishedTguiDirty;
    private bool _publishedTguiClothes;
    private bool _tguiSlotsOpen;
    private TguiData? _publishedEditorState;
    private sealed record SlotPreview(HumanoidCharacterProfile Profile, EntityUid Doll, string Mode, string? Job,
        (string? Slot, string? Hand) Filters, TguiData Fields);
    private SlotPreview? _slotPreview;
    private readonly Queue<string> _pendingIcons = new();
    private const int IconsPerFrame = 12;
    private bool _publishedTattoosBanned;
    private CharacterEditorWindow? EditorWindow
    {
        get
        {
            for (Control? parent = Parent; parent != null; parent = parent.Parent)
                if (parent is CharacterEditorWindow window) return window;
            return null;
        }
    }
    private int _publishedSupporterBonus = -1;
    private bool _publishedSpeechBubbleAccess;
    private float _tguiRefresh;
    private bool _tguiPublishPending;
    private static TguiSpriteImages _tguiImages => TguiSpriteImages.Shared;
    private readonly Dictionary<int, (string Id, string Image, string Status)> _headshotPreviews = new();
    private readonly Dictionary<int, Guid> _headshotReads = new();
    private string _tguiMode = "appearance";
    private readonly Content.Client._DeepLagoon.Tattoos.TattooEditorData _tattooEditor = new();
    private string _tattooStatus = "";
    private bool _tattooFileBusy;
    private int _tattooImportRevision;

    // A retry can reach the client after the first drawing was already accepted.
    // Both attempts originate from the same uncommitted slot in the same draft.
    internal static bool MatchesTattooSlot(TguiActionData args, int draft, int count) =>
        args.TryInt("draftId", out var source) && source == draft &&
        args.TryInt("expectedCount", out var expected) && expected == count;

    // Keep an empty template out of the profile and undo history until the
    // artwork or imported file has actually been accepted.
    private bool PrepareTattoo(TguiActionData args, List<Tattoo> current, out List<Tattoo> next)
    {
        if (!MatchesTattooSlot(args, _draftId, current.Count))
        {
            next = current;
            PublishTguiProfile();
            return false;
        }
        if (Content.Client._DeepLagoon.Tattoos.TattooEditorData.TryApply("tattoo-add", args, current, out next, out _tattooStatus)
            && current.Count < Tattoo.MaxTattoos
            && _entManager.TryGetComponent<HumanoidAppearanceComponent>(PreviewDummy, out var humanoid)
            && Content.Shared._DeepLagoon.Tattoos.TattooBody.Allows(humanoid, next[^1].BodyPart, _prototypeManager))
            return true;

        if (string.IsNullOrEmpty(_tattooStatus)) _tattooStatus = "Выбранная область недоступна.";
        PublishTguiProfile();
        return false;
    }

    private async void HandleTattooBake(TguiActionData args)
    {
        if (Profile == null || args.String("recipe") is not { } recipe) return;
        List<Tattoo> next;
        Tattoo basis;
        if (args.String("id") == "local")
        {
            if (!PrepareTattoo(args, Profile.Appearance.Tattoos, out next)) return;
            basis = next[^1];
            if (!args.TryFloat("x", out var x) || !args.TryFloat("y", out var y)
                || !args.TryFloat("scale", out var scale) || !args.TryFloat("rotation", out var rotation)
                || !args.TryFloat("opacity", out var opacity)) return;
            basis.X = x; basis.Y = y; basis.Scale = scale; basis.Rotation = rotation; basis.Opacity = opacity;
            if (!basis.IsValid()) return;
        }
        else
        {
            if (!Content.Client._DeepLagoon.Tattoos.TattooEditorData.TryApply("tattoo-transform", args, Profile.Appearance.Tattoos, out next, out _tattooStatus)
                || next.FirstOrDefault(t => t.Id == args.String("id")) is not { } existing) return;
            basis = existing;
        }
        var slot = CharacterSlot;
        var original = Profile;
        var draft = _draftId;
        _tattooFileBusy = true; _tattooStatus = "Сервер подтверждает рисунок…"; PublishTguiProfile();
        try
        {
            var result = await IoCManager.Resolve<IEntityManager>().System<Content.Client._DeepLagoon.Tattoos.TattooArtworkSystem>().Authorize(basis, recipe);
            if (Disposed || (_profileWeb == null && _nativeTattoos == null) || Profile == null ||
                CharacterSlot != slot || _draftId != draft) return;
            if (!AllowDraftTattoos || !CharacterDraftHistory.SameEditableFields(original, Profile))
            {
                _tattooStatus = "Настройки или персонаж изменились. Подтвердите рисунок ещё раз.";
                return;
            }
            var appearance = Profile.Appearance.Clone(); next[next.FindIndex(t => t.Id == basis.Id)] = result;
            _appearanceRedo = null;
            appearance.Tattoos = next; Profile = Profile.WithCharacterAppearance(appearance);
            _tattooStatus = ""; ReloadProfilePreview(); SetDirty();
        }
        catch (Exception e) { if (_draftId == draft) _tattooStatus = e.Message; }
        finally { _tattooFileBusy = false; if (_profileWeb != null && CharacterSlot == slot) PublishTguiProfile(); }
    }

    private async void HandleTattooFileAction(string action, Tattoo template, bool create = false)
    {
        if (Profile == null) return;
        var original = Profile;
        var draft = _draftId;
        var slot = CharacterSlot; _tattooFileBusy = true; _tattooStatus = "Выбор PNG…"; PublishTguiProfile();
        try
        {
            if (action == "tattoo-export")
            {
                var status = await Content.Client._DeepLagoon.Tattoos.TattooFileDialogs.Export(template);
                if (_draftId == draft) _tattooStatus = status;
            }
            else
            {
                var result = await Content.Client._DeepLagoon.Tattoos.TattooFileDialogs.Import(template);
                if (Disposed || (_profileWeb == null && _nativeTattoos == null) || Profile == null ||
                    CharacterSlot != slot || _draftId != draft) return;
                _tattooStatus = result.Status;
                if (result.Tattoo == null) return;
                if (_requirements.TattoosBanned || !_cfgManager.GetCVar(Content.Shared._DeepLagoon.Tattoos.TattooCVars.Enabled)
                    || (create ? !CharacterDraftHistory.SameEditableFields(original, Profile) || Profile.Appearance.Tattoos.Count >= Tattoo.MaxTattoos
                        : !Profile.Appearance.Tattoos.Any(t => t.ContentEquals(template))))
                { _tattooStatus = "Настройки или рисунок изменились. Повторите загрузку PNG."; return; }
                var appearance = Profile.Appearance.Clone();
                if (create)
                    appearance.Tattoos.Add(result.Tattoo);
                else
                    appearance.Tattoos[appearance.Tattoos.FindIndex(t => t.Id == template.Id)] = result.Tattoo;
                _appearanceRedo = null;
                Profile = Profile.WithCharacterAppearance(appearance); ReloadProfilePreview(); SetDirty();
            }
        }
        finally
        {
            _tattooFileBusy = false;
            // Cancelling a native picker may finish before a busy state was published.
            if (create && _draftId == draft) _tattooImportRevision++;
            if (_profileWeb != null && CharacterSlot == slot) PublishTguiProfile();
        }
    }
    private readonly Control _editorSettingsTab = new();
    private CharacterEditorAppearance _editorAppearance = new();
    private readonly Dictionary<string, string> _companyWebImages = new();
    private string? _catalogKey;
    private readonly Dictionary<Control, bool> _nativeTabVisibility = new();
    private Control? _nativeSpriteParent;
    private bool _clothesBeforeMarkings;

    internal void StartEditorDocument()
    {
        if (_tguiMode == "native" || _profileWeb is not { VisibleInTree: true, UsingNative: false } panel)
            return;
        panel.Web.Visible = true;
        panel.Web.AttachVisibleDocument();
    }

    private void InitializeTguiEditor()
    {
        _prototypeManager.PrototypesReloaded += ReloadTguiCatalog;
        _preferencesManager.PrivateLoadoutsChanged += RefreshPrivateLoadouts;
        _editorAppearance.Load(_resManager);
        TabContainer.AddChild(_editorSettingsTab);
        _profileWeb = new TguiPanel(suspendWhenHidden: true, inheritChatAppearance: false, showWindowControls: false, forceTgui: true) { Name = "CharacterTgui" };
        // One already presented editor can reuse its local document during the lobby.
        _profileWeb.Web.ReuseEditorDocument = true;
        Markings.DeferNativeLists = true;
        _profileWeb.OnAction += (action, payload) => HandleTguiProfileAction(action, payload);
        _personalLoadoutEditor.TguiMode = true;
        _nativeSpriteParent = SpriteView.Parent;
        // One browser owns every editor control and the shared animated background.
        // SpriteView remains the engine renderer, transparently above that background.
        for (var tab = 0; tab < TabContainer.ChildCount; tab++)
            foreach (var child in TabContainer.GetChild(tab).Children)
            {
                _nativeTabVisibility[child] = child.Visible;
                child.Visible = false;
            }
        IdentityNative.Visible = ProfileHighlight.Visible = ShowClothes.Visible = false;
        PreviewColumn.Visible = false;
        SpriteView.Orphan();
        SpriteView.MouseFilter = MouseFilterMode.Ignore;
        TabContainer.Orphan();
        TabContainer.Visible = false;
        _tguiHost = new TguiEditorHost(TabContainer, _profileWeb, SpriteView,
            _entManager.System<Robust.Client.GameObjects.SpriteSystem>());
        EditorColumn.AddChild(_tguiHost);
        _profileWeb.SetNativeFallback(RestoreNativeEditor, onForcedWebFailure: true);
        _profileWeb.SetTguiRestore(RestoreTguiEditor);
        TabContainer.OnTabChanged += SelectTguiTab;
        SelectTguiTab(TabContainer.CurrentTab);
    }

    private void ReloadTguiCatalog(PrototypesReloadedEventArgs args)
    {
        _catalogKey = null;
        _selectionCatalogKey = null;
        _tguiImages.Reset();
        _pendingIcons.Clear();
        _profilePortrait = null;
        _hairPreviewKey = "";
        _personalLoadoutEditor.ResetTguiCache();
        _previewRequirementsChanged = true;
        _companyWebImages.Clear();
        UserInterfaceManager.DeferAction(() => { if (!Disposed) PublishTguiProfile(); });
    }

    private void RefreshPrivateLoadouts()
    {
        if (Profile == null || Disposed)
            return;
        var system = _entManager.System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>();
        system.RemoveInaccessible(Profile, _playerManager.LocalSession);
        _draft.RemoveInaccessible(system, _playerManager.LocalSession);
        _slotPreview = null;
        _publishedEditorState = null;
        _profilePortrait = null;
        _previewRequirementsChanged = true;
        _personalLoadoutEditor.ResetTguiCache();
        _personalLoadoutEditor.CloseBackpackPreview();
        _previewEquipmentProfile = null;
        RefreshPersonalLoadouts();
        ReloadPreview();
        SetDirty();
        DescribeDraft();
        PublishTguiProfile();
    }

    [Obsolete("Controls should only be removed from UI tree instead of being disposed")]
    protected override void Dispose(bool disposing)
    {
        if (disposing) _prototypeManager.PrototypesReloaded -= ReloadTguiCatalog;
        if (disposing)
        {
            _preferencesManager.PrivateLoadoutsChanged -= RefreshPrivateLoadouts;
            ClearStage();
            ReleasePreviewDummy();
            CloseColorPicker();
            CloseCatalog();
            CloseBackpackEditor();
        }
        if (disposing && _tguiHost is { Parent: null })
        {
            _tguiHost.Dispose();
        }
        base.Dispose(disposing);
    }

    private void RestoreNativeEditor()
    {
        if (_tguiHost?.Parent == null || _profileWeb == null) return;
        CloseCatalog();
        CloseBackpackEditor();
        Markings.DeferNativeLists = false;
        UpdateMarkings();
        UpdateHairPickers();
        UpdateCMarkingsHair();
        UpdateCMarkingsFacialHair();
        ClearStage();
        UnfinishedDrawing = false;
        _tguiSlotsOpen = false;
        ClearSlotPicker();
        _slotPreview = null;
        _publishedEditorState = null;
        _pendingIcons.Clear();
        SpriteView.Visible = true;
        SpriteView.SetSize = new System.Numerics.Vector2(232, 320);
        SpriteView.Scale = new System.Numerics.Vector2(7);
        SpriteView.Stretch = Robust.Client.UserInterface.Controls.SpriteView.StretchMode.None;
        SpriteView.Margin = new Thickness(4);
        _profileWeb.Visible = false;
        TabContainer.Orphan();
        SpriteView.Orphan();
        _tguiHost.Orphan();
        EditorColumn.AddChild(TabContainer);
        _nativeSpriteParent?.AddChild(SpriteView);
        TabContainer.Visible = true;
        foreach (var (control, visible) in _nativeTabVisibility) control.Visible = visible;
        IdentityNative.Visible = ProfileHighlight.Visible = ShowClothes.Visible = PreviewColumn.Visible = true;
        _personalLoadoutEditor.TguiMode = false;
        // The web editor deliberately does not construct the native slot buttons.
        _previewEquipmentProfile = null;
        TabContainer.OnTabChanged -= SelectTguiTab;
        if (_tguiMode == "markings") ShowClothes.SetClickPressed(_clothesBeforeMarkings);
        _tguiMode = "native";
        for (var i = 0; i < TabContainer.ChildCount; i++)
        {
            if (TabContainer.GetChild(i) != _editorSettingsTab) continue;
            if (TabContainer.CurrentTab == i) TabContainer.CurrentTab = 0;
            TabContainer.SetTabVisible(i, false);
            break;
        }
        RefreshJobs();
        RefreshTraits();
        RefreshSavedItems();
        UpdateJobPriorities();
        InitializeNativeExtras();
        InvalidateMeasure();
        if (Profile != null) ReloadPreview();
        EditorRendererChanged?.Invoke();
    }

    private void RestoreTguiEditor()
    {
        if (_tguiHost == null || _profileWeb == null) return;
        Markings.DeferNativeLists = true;
        TabContainer.Orphan();
        SpriteView.Orphan();
        for (var tab = 0; tab < TabContainer.ChildCount; tab++)
            foreach (var control in TabContainer.GetChild(tab).Children)
            {
                _nativeTabVisibility.TryAdd(control, control.Visible);
                control.Visible = false;
            }
        if (TabContainer.GetChild(TabContainer.CurrentTab) == _nativeBody?.Parent ||
            TabContainer.GetChild(TabContainer.CurrentTab) == _nativeTattoos?.Parent)
            TabContainer.CurrentTab = 0;
        IdentityNative.Visible = ProfileHighlight.Visible = ShowClothes.Visible = PreviewColumn.Visible = false;
        TabContainer.Visible = false;
        for (var i = 0; i < TabContainer.ChildCount; i++)
            if (TabContainer.GetChild(i) == _editorSettingsTab) TabContainer.SetTabVisible(i, true);
        _tguiHost.AddChild(TabContainer);
        _tguiHost.AddChild(SpriteView);
        EditorColumn.AddChild(_tguiHost);
        _profileWeb.Visible = true;
        _personalLoadoutEditor.TguiMode = true;
        _personalLoadoutEditor.ResetTguiCache();
        TabContainer.OnTabChanged += SelectTguiTab;
        _publishedTguiProfile = null;
        SelectTguiTab(TabContainer.CurrentTab);
        EditorRendererChanged?.Invoke();
    }

    private string TguiTabMode(int tab)
    {
        var child = TabContainer.GetChild(tab);
        if (child == _editorSettingsTab) return "settings";
        if (child == _speechBarkTab) return "voice";
        if (child == _personalLoadoutEditor) return "equipment";
        if (child == _savedItemsTab) return "saved";
        if (child == _flavorText) return "flavor";
        return tab switch { 0 => "appearance", 1 => "jobs", 2 => "traits", 3 => "company", _ => "markings" };
    }

    private void SelectTguiTab(int tab)
    {
        if (_profileWeb == null) return;
        CloseColorPicker();
        CloseCatalog();
        var wasMarkings = _tguiMode == "markings";
        _tguiMode = TguiTabMode(tab);
        if (_tguiMode != "markings") UnfinishedDrawing = false;
        if (_tguiMode != "equipment") CloseBackpackEditor();
        if (_tguiMode == "markings" && !wasMarkings)
        {
            _clothesBeforeMarkings = ShowClothes.Pressed;
            ShowClothes.SetClickPressed(false);
            ReloadPreview();
        }
        else if (wasMarkings && _tguiMode != "markings")
        {
            ShowClothes.SetClickPressed(_clothesBeforeMarkings);
            ReloadPreview();
        }
        _profileWeb.Visible = _tguiMode != "native";
        _tguiHost?.InvalidateArrange();
        PublishTguiProfile();
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (_tguiPublishPending)
        {
            _tguiPublishPending = false;
            FlushTguiProfile();
        }
        // A fast scroll or changing the gallery angle can expose dozens of new
        // RSI layers at once. Do not decode a whole page before handling input.
        if (_pendingIcons.Count != 0)
        {
            if (_profileWeb is { VisibleInTree: true, UsingNative: false } && Profile != null)
            {
                var batch = new string[Math.Min(_pendingIcons.Count, IconsPerFrame)];
                for (var i = 0; i < batch.Length; ++i)
                    batch[i] = _pendingIcons.Dequeue();
                SendIconBatch(_profileWeb, batch);
            }
            else
                _pendingIcons.Clear();
        }
        _tguiRefresh -= args.DeltaSeconds;
        if (_tguiRefresh > 0) return;
        _tguiRefresh = 0.2f;
        var bubbleAccess = CanCustomizeSpeechBubble();
        if (_speechBubbleRow is { } row && row.Visible != bubbleAccess)
            UpdateSpeechBarkControls();
        if (_profileWeb == null || !_profileWeb.VisibleInTree) return;
        var bonus = _entManager.System<Content.Shared._DeepLagoon.DiscordLink.SharedDiscordBoostSystem>().GetLoadoutPointBonus(_playerManager.LocalSession);
        if (!ReferenceEquals(Profile, _publishedTguiProfile) || IsDirty != _publishedTguiDirty || ShowClothes.Pressed != _publishedTguiClothes || bonus != _publishedSupporterBonus || bubbleAccess != _publishedSpeechBubbleAccess || _requirements.TattoosBanned != _publishedTattoosBanned
            || (Profile != null && _personalLoadoutEditor.PreviewSettingsChanged()))
            PublishTguiProfile();
    }

    private void PublishTguiProfile() => _tguiPublishPending = true;

    private void FlushTguiProfile()
    {
        if (_tguiMode != "native" && Profile != null)
        {
            var changed = _personalLoadoutEditor.UpdatePreviewSettings();
            if (changed || _previewRequirementsChanged)
                _slotPreview = null;
            if ((changed || _previewRequirementsChanged) && ShowClothes.Pressed && _entManager.EntityExists(PreviewDummy))
            {
                _previewEquipmentProfile = null;
                ReloadPreview();
            }
            _previewRequirementsChanged = false;
        }
        TrackDraft();
        RefreshStage();
        RefreshNativeExtras();
        PublishCatalog();
        if (_libraryWindow != null)
            _libraryWindow.Panel.SetState("CharacterHeadshotLibrary", CreateTguiProfileState("flavor").ToString());
        if (_profileWeb == null) return;
        _publishedTguiProfile = Profile;
        _publishedTguiDirty = IsDirty;
        _publishedTattoosBanned = _requirements.TattoosBanned;
        _publishedTguiClothes = ShowClothes.Pressed;
        _publishedSupporterBonus = _entManager.System<Content.Shared._DeepLagoon.DiscordLink.SharedDiscordBoostSystem>().GetLoadoutPointBonus(_playerManager.LocalSession);
        _publishedSpeechBubbleAccess = CanCustomizeSpeechBubble();
        if (_tguiMode != "native")
        {
            var catalogKey = $"{_tguiMode}|{Profile?.Species.Id}|{Profile?.Sex}|{Profile?.UnrestrictedMarkings}|{TabContainer.ChildCount}|{_publishedSupporterBonus}|{IoCManager.Resolve<ILocalizationManager>().DefaultCulture?.Name}";
            PublishProfileState(_profileWeb, _tguiMode, catalogKey, ref _catalogKey);
        }
    }

    // Split the static catalogue as it is built. Computing the complete profile again here
    // would repeat the loadout, tattoo, portrait and slot work on the first frame of each tab.
    private void PublishProfileState(TguiPanel panel, string mode, string key, ref string? lastKey, string? kind = null)
    {
        var catalog = key != lastKey ? new TguiData() : null;
        var state = BuildProfileState(mode, catalog != null, catalog, splitEquipment: true);
        if (catalog != null)
        {
            panel.SetStaticData(catalog.ToString());
            lastKey = key;
        }
        if (kind != null)
        {
            panel.SetIncrementalState("CharacterCatalog", state.String("kind", kind));
            return;
        }
        IncludeSlotPreview(state);
        PublishEditorState(state);
    }

    private void PublishEditorState(TguiData state)
    {
        _publishedEditorState = state;
        _profileWeb!.SetIncrementalState("CharacterEditor", WithSlotPicker(state));
    }

    // Retain the two immutable fields on this tab until an input changes. Closing is
    // local and rotations do not walk the loadout or re-encode all the sprite layers.
    private bool CanReuseSlotPreview() => _slotPreview is { } saved
        && ReferenceEquals(saved.Profile, Profile) && saved.Doll == PreviewDummy
        && saved.Mode == _tguiMode && saved.Job == JobOverride?.ID
        && saved.Filters == _personalLoadoutEditor.PreviewFilters;

    private void IncludeSlotPreview(TguiData state)
    {
        if (!CanReuseSlotPreview())
            _slotPreview = null;

        if (_slotPreview == null && _tguiSlotsOpen && Profile is { } profile)
        {
            RefreshPersonalLoadouts();
            var fields = new TguiData()
                .Array("previewSlots", _personalLoadoutEditor.CreateTguiSlots(PreviewDummy))
                .Array("previewHands", _personalLoadoutEditor.CreateTguiHands());
            _slotPreview = new SlotPreview(profile, PreviewDummy, _tguiMode, JobOverride?.ID,
                _personalLoadoutEditor.PreviewFilters, fields);
        }
        if (_slotPreview != null)
            state.Include(_slotPreview.Fields);
    }

    private void OpenSlotPreview()
    {
        // A pending change owns the next publication. Do not mix its doll with
        // an older draft, or replay the old catalogue while changing tabs.
        if (_tguiPublishPending || _previewRequirementsChanged || _personalLoadoutEditor.PreviewSettingsChanged()
            || !ReferenceEquals(_publishedTguiProfile, Profile) || _publishedEditorState == null
            || _profileWeb == null || _tguiMode == "native")
        {
            PublishTguiProfile();
            return;
        }

        if (CanReuseSlotPreview()) return;
        var state = _publishedEditorState.Snapshot();
        IncludeSlotPreview(state);
        PublishEditorState(state);
    }

    /// <summary>Current draft state; saving still uses LobbyUIController and server preferences.</summary>
    public TguiData CreateTguiProfileState(string mode, bool includeCatalogs = true) =>
        BuildProfileState(mode, includeCatalogs, null);

    private TguiData BuildProfileState(string mode, bool includeCatalogs, TguiData? catalog, bool splitEquipment = false)
    {
        var data = splitEquipment && mode == "equipment" && Profile != null
            ? _personalLoadoutEditor.CreateTguiState(split: true) : new TguiData();
        data.String("mode", mode).Bool("available", Profile != null)
            .Bool("maximized", EditorWindow?.Maximized == true).Bool("dirty", IsDirty).Bool("showClothes", ShowClothes.Pressed).Bool("libraryOpen", _libraryWindow != null);
        data.Bool("colorPickerOpen", _colorWindow != null).Object("colorPickerResult", _colorPickerResult)
            .Array("combinedMarkingCategories", _combineMarkings.Select(key => new TguiData().String("id", key)))
            .Bool("previewAroused", _previewGenitalAroused).Bool("canPreviewAroused", CanPreviewArousal);
        data.Object("appearance", _editorAppearance.Data());
        data.String("previewFloor", _tguiImages.Frame(new SpriteSpecifier.Texture(new ResPath("Tiles/steel.png"))));
        data.Bool("extendedHeadshot", _entManager.System<Content.Shared._DeepLagoon.DiscordLink.SharedDiscordBoostSystem>().GetSupporterTier(_playerManager.LocalSession) >= 2);
        if (SetupState != null) data.Object("setup", SetupState());
        if (Profile is not { } p) return data;
        data.Bool("faceEquipment", HasFaceEquipment())
            .Number("rotation", (int)_previewRotation);
        data.Bool("canUndo", !_tattooFileBusy && _draft.CanMove(false, AllowDraftTattoos))
            .Bool("canRedo", !_tattooFileBusy && _draft.CanMove(true, AllowDraftTattoos))
            .Bool("editorBusy", _tattooFileBusy)
            .Number("draftId", _draftId).Number("pendingSlot", _pendingSlot ?? -1)
            .Array("changes", _draftChanges);
        data.Bool("canUndoAppearance", !_tattooFileBusy && _appearanceBaseline != null
                && (!SameAppearanceSelection(p.Appearance, _appearanceBaseline) || !_combineMarkings.SetEquals(_appearanceBaselineCombine)))
            .Bool("canRedoAppearance", !_tattooFileBusy && _appearanceRedo != null
                && (!SameAppearanceSelection(p.Appearance, _appearanceRedo) || !_combineMarkings.SetEquals(_appearanceRedoCombine)));
        if (mode == "appearance") data.Array("bodyFeatures", BodyCustomizationData());
        if (mode == "voice") data.Object("speechBarks", BuildSpeechBarkData()).Array("speechBarkVoices", SpeechBarkOptions());
        data.Bool("canUsePlantigradeLegs", _prototypeManager.Index(p.Species).PlantigradeSprites != null)
            .Bool("plantigradeLegs", p.Appearance.PlantigradeLegs);
        data.String("previewJob", (JobOverride ?? _controller.GetPreferredJob(p)).LocalizedName);
        // Standalone snapshots include the inventory. Live panels attach it only on demand.
        if (!splitEquipment && (mode == "equipment" || _tguiSlotsOpen))
        {
            data.Array("previewSlots", _personalLoadoutEditor.CreateTguiSlots(PreviewDummy));
            data.Array("previewHands", _personalLoadoutEditor.CreateTguiHands());
        }
        catalog ??= data;
        if (includeCatalogs) catalog.Array("tabs", Enumerable.Range(0, TabContainer.ChildCount)
            .Where(i => TabContainer.GetChild(i) != _nativeBody?.Parent && TabContainer.GetChild(i) != _nativeTattoos?.Parent)
            .Select(i => new TguiData().Number("id", i)
            .String("name", Loc.GetString("dl-character-editor-tab-" + TguiTabMode(i)))
            .String("mode", TguiTabMode(i))));
        if (mode == "saved") data.Array("savedItems", _savedItemEntities.Where(_entManager.EntityExists).Select(entity =>
            new TguiData().String("name", _entManager.GetComponent<MetaDataComponent>(entity).EntityName)
                .Array("images", _tguiImages.EntityImages(entity))));
        data.String("oocNotes", p.OocNotes).Bool("hasHeadshot", p.HeadshotId.Length > 0).String("flavorText", p.FlavorText).Number("maxFlavorLength", HumanoidCharacterProfile.MaxDescLength);
        if (mode == "flavor" && CharacterSlot is { } headshotSlot)
        {
            EnsureHeadshotPreview(headshotSlot, p.HeadshotId);
            var preview = _headshotPreviews[headshotSlot];
            data.String("headshot", preview.Image).String("headshotStatus", preview.Status);
            data.Object("gallery", GalleryState(headshotSlot));
        }
        if (mode == "equipment")
        {
            if (!splitEquipment)
                data.Object("equipment", _personalLoadoutEditor.CreateTguiState());
            if (_backpackEditorOpen)
                data.Object("backpack", _personalLoadoutEditor.CreateTguiBackpack(() => _controller.LoadProfileEntity(p, JobOverride, false)));
        }
        if (mode == "markings")
        {
            data.Object("tattooEditor", _tattooEditor.Build(PreviewDummy, p.Appearance.Tattoos, _tattooStatus)
                .Bool("fileBusy", _tattooFileBusy).Number("draftId", _draftId).Number("importRevision", _tattooImportRevision));
            data.Array("markings", MarkingSelectionData());
            if (includeCatalogs) catalog.Array("markingOptions", MarkingOptionData());
        }
        var status = TraitSelection.Evaluate(p, _prototypeManager, _cfgManager, TraitSelection.PreferredJob(p));
        data.Bool("traitsValid", status.Valid);
        var species = _prototypeManager.Index(p.Species);
        data.String("profilePortrait", ProfilePortrait());
        if (mode == "appearance") AddHairPreviews(data);
        data.String("name", p.Name).Number("age", p.Age).String("species", p.Species.Id)
            .String("speciesName", Loc.GetString(species.Name))
            .String("customSpeciesName", p.CustomSpeciesName)
            .Number("maxNameLength", HumanoidCharacterProfile.MaxNameLength)
            .Number("maxCustomSpeciesNameLength", HumanoidCharacterProfile.MaxCustomSpeciesNameLength)
            .Bool("markingSpeciesRestricted", !p.UnrestrictedMarkings && p.Species.Id != "Synth")
            .Number("sex", (int)p.Sex).Number("gender", (int)p.Gender)
            .Number("spawn", (int)(p.SpawnPriority == SpawnPriorityPreference.Apartment ? SpawnPriorityPreference.Apartment : SpawnPriorityPreference.None))
            .String("spawnLabel", Loc.GetString("dl-character-spawn-location"))
            .String("spawnHint", Loc.GetString("dl-character-spawn-location-hint"))
            .Number("height", p.Appearance.Height).Number("width", p.Appearance.Width)
            .Number("originalHeight", _draft.Original?.Appearance.Height ?? p.Appearance.Height)
            .String("hairStyle", p.Appearance.HairStyleId).String("beardStyle", p.Appearance.FacialHairStyleId)
            .String("hairColor", p.Appearance.HairColor.ToHexNoAlpha()).String("beardColor", p.Appearance.FacialHairColor.ToHexNoAlpha())
            .String("eyeColor", p.Appearance.EyeColor.ToHexNoAlpha()).String("skinColor", p.Appearance.SkinColor.ToHexNoAlpha())
            .String("bloodColor", p.BloodColor.Length == 0 ? "#800000" : p.BloodColor).Bool("customBloodColor", p.BloodColor.Length > 0)
            .Bool("hairLocked", _markingManager.MustMatchSkin(p.Species, HumanoidVisualLayers.Hair, out _, _prototypeManager))
            .Bool("beardLocked", _markingManager.MustMatchSkin(p.Species, HumanoidVisualLayers.FacialHair, out _, _prototypeManager))
            .Number("skinTone", Skin.Value).Bool("humanSkin", species.SkinColoration == HumanoidSkinColor.HumanToned)
            .Number("minAge", species.MinAge).Number("maxAge", species.MaxAge)
            .Number("erp", (int)p.ERPConsent).Number("noncon", (int)p.NonConConsent).Number("vore", (int)p.VoreConsent)
            .Array("physiology", Content.Client._DeepLagoon.InteractionPanel.BlueMoonPreferencesData.Options(p.ArousalPreferences))
            .Number("unavailable", (int)p.PreferenceUnavailable).String("company", p.Company);
        if (mode == "appearance" && includeCatalogs)
        {
            catalog.Array("speciesOptions", _species.Select(s => Choice(s.ID, Loc.GetString(s.Name))))
                .Array("sexOptions", species.Sexes.Select(s => Choice(((int)s).ToString(), Loc.GetString($"humanoid-profile-editor-sex-{s.ToString().ToLowerInvariant()}-text"))))
                .Array("genderOptions", Enum.GetValues<Gender>().Select(g => Choice(((int)g).ToString(), Loc.GetString($"humanoid-profile-editor-pronouns-{g.ToString().ToLowerInvariant()}-text"))))
                .Array("spawnOptions", new[]
                {
                    Choice(((int)SpawnPriorityPreference.None).ToString(), Loc.GetString("dl-character-spawn-station")),
                    Choice(((int)SpawnPriorityPreference.Apartment).ToString(), Loc.GetString("humanoid-profile-editor-preference-spawn-priority-apartment")),
                })
                .Array("hairOptions", HairChoices(false)).Array("beardOptions", HairChoices(true));
        }
        else if (mode == "jobs")
        {
            if (includeCatalogs) catalog.Array("departments", _prototypeManager.EnumeratePrototypes<DepartmentPrototype>().Where(d => !d.EditorHidden)
                .OrderBy(d => Loc.GetString(d.Name)).Select(d => new TguiData().String("id", d.ID).String("name", Loc.GetString(d.Name))
                    .Array("jobs", d.Roles.Select(id => _prototypeManager.Index(id)).Where(j => j.SetPreference)
                        .OrderBy(j => j.LocalizedName).Select(JobData))));
            else
            {
                var jobs = new TguiData();
                foreach (var job in _prototypeManager.EnumeratePrototypes<JobPrototype>().Where(job => job.SetPreference))
                    jobs.Object(job.ID, JobDynamicData(job));
                data.Object("jobState", jobs);
            }
        }
        else if (mode == "traits")
        {
            if (includeCatalogs)
            {
                catalog.Array("traitGroups", new[]
                {
                    Choice("speech", Loc.GetString("trait-category-speech")),
                    Choice("physical", Loc.GetString("trait-category-physical")),
                    Choice("quirks", Loc.GetString("trait-category-quirks"))
                });
                catalog.Array("traits", _prototypeManager.EnumeratePrototypes<TraitPrototype>()
                    .Where(t => !t.Disabled).OrderBy(t => Loc.GetString(t.Name)).Select(TguiTraitData));
            }
            else
            {
                var traits = new TguiData();
                foreach (var trait in _prototypeManager.EnumeratePrototypes<TraitPrototype>().Where(t => !t.Disabled))
                    traits.Object(trait.ID, TguiTraitState(trait));
                data.Object("traitState", traits);
            }
            data.Object("traitBudget", new TguiData().Number("points", status.Points).Number("slots", status.Slots)
                .Number("maxSlots", status.MaxSlots).Bool("valid", status.Valid)
                .Array("reasons", builder => builder.Append(string.Join(',', status.Reasons.Select(GameWebView.Quote)))));
        }
        else if (mode == "company")
        {
            var companies = _prototypeManager.EnumeratePrototypes<CompanyPrototype>().Where(c => !c.Disabled && _companyManager.IsAllowed(c.ID));
            if (includeCatalogs) catalog.Array("companyOptions", companies.OrderBy(c => c.ID == "None" ? "" : c.Name).Select(c => Choice(c.ID, c.Name)
                .String("descriptionHtml", WebChatMessageFormatter.ToHtml(FormattedMessage.FromMarkupPermissive(string.IsNullOrEmpty(c.Description) ? "" : Loc.GetString(c.Description))))
                .String("image", CompanyDataImage(c)).String("wikiUrl", IoCManager.Resolve<WikiRoutingConfiguration>().Read().Resolve(new[] { "company:" + c.ID }, WikiRoutingConfiguration.External(c.WikiUrl)))));
            if (_prototypeManager.TryIndex<CompanyPrototype>(p.Company, out var company))
                data.String("companyDescriptionHtml", WebChatMessageFormatter.ToHtml(FormattedMessage.FromMarkupPermissive(
                        string.IsNullOrEmpty(company.Description) ? "" : Loc.GetString(company.Description))))
                    .String("companyImage", CompanyDataImage(company));
        }
        return data;
    }

    private static TguiData Choice(string id, string name) => new TguiData().String("id", id).String("name", name);

    private void EnsureHeadshotPreview(int slot, string id)
    {
        if (_headshotPreviews.TryGetValue(slot, out var cached) && cached.Id == id)
            return;

        _headshotPreviews[slot] = (id, "", id.Length > 0 ? "Загрузка предпросмотра…" : "");
        if (id.Length == 0)
        {
            _headshotReads.Remove(slot);
            return;
        }

        var request = Guid.NewGuid();
        _headshotReads[slot] = request;
        _entManager.System<Content.Client._DeepLagoon.CharacterInfo.HeadshotSystem>().Read(slot, null, (bytes, mime, returnedId, error) =>
        {
            if (Disposed || !_headshotReads.TryGetValue(slot, out var currentRequest) || currentRequest != request)
                return;

            // Keep this generation while the image is selected: Read can first
            // return a local preview, then deliver a replacement after hash validation.
            _headshotPreviews[slot] = (id,
                error.Length == 0 && bytes.Length > 0 && returnedId == id ? HeadshotImage(bytes, mime) : "",
                error);
            if (CharacterSlot == slot)
                PublishTguiProfile();
        });
    }

    private static string HeadshotImage(byte[] bytes, string mime) => $"data:{mime};base64,{Convert.ToBase64String(bytes)}";

    private IEnumerable<TguiData> HairChoices(bool beard)
    {
        if (Profile == null) yield break;
        var empty = beard ? HairStyles.DefaultFacialHairStyle : HairStyles.DefaultHairStyle;
        yield return Choice(empty, beard ? "Без бороды" : "Без волос");
        var category = beard ? MarkingCategories.FacialHair : MarkingCategories.Hair;
        var choices = _markingManager.MarkingsByCategoryAndSpecies(category, Profile.Species, Profile.UnrestrictedMarkings).Values
            .Where(m => m.ID != empty && _markingManager.CanBeApplied(Profile.Species, Profile.Sex, m, _prototypeManager, Profile.UnrestrictedMarkings))
            .Select(m => (m.ID, Name: Loc.GetString($"marking-{m.ID}")))
            .OrderBy(m => m.Name);
        foreach (var (id, name) in choices)
            yield return Choice(id, name).String("iconId", "marking/" + id);
    }

    private TguiData JobData(JobPrototype job)
    {
        return JobDynamicData(job).String("id", job.ID).String("name", job.LocalizedName).String("description", job.LocalizedDescription)
            .String("icon", _tguiImages.Frame(_prototypeManager.Index(job.Icon).Icon))
            .Bool("hasCatalog", _personalLoadoutEditor.HasTguiRoleCatalog(job.ID));
    }

    private TguiData JobDynamicData(JobPrototype job)
    {
        var allowed = _requirements.IsAllowed(job, CharacterDraftHistory.Selected(_preferencesManager.Preferences), out var reason);
        return new TguiData().Bool("allowed", allowed).String("reason", reason?.ToString() ?? "")
            .Number("priority", (int)(Profile?.JobPriorities.GetValueOrDefault(job.ID, JobPriority.Never) ?? JobPriority.Never));
    }

    private TguiData TguiTraitData(TraitPrototype trait)
    {
        // These groups organize the editor; the prototype categories still govern selection.
        var group = trait.Category?.Id switch
        {
            "SpeechTraits" or "LanguageTraits" => "speech",
            "Physical" or "Disabilities" or "Visual" or "Auditory" or "Height" => "physical",
            _ => "quirks"
        };

        return TguiTraitState(trait).String("id", trait.ID).String("name", Loc.GetString(trait.Name))
            .String("description", trait.Description is { } description ? Loc.GetString(description) : "")
            .String("categoryId", trait.Category?.Id)
            .Bool("gearAccess", trait.Requirements.Any(r => r.Kind == TraitRequirementKind.RestrictedGear && !r.Inverted))
            .String("category", trait.Category is { } category && _prototypeManager.TryIndex(category, out var cat)
                ? Loc.GetString(cat.Name) : Loc.GetString("humanoid-profile-editor-traits-default-category"))
            .String("group", group)
            .Number("points", trait.Points).Number("slots", trait.Slots);
    }

    private TguiData TguiTraitState(TraitPrototype trait)
    {
        if (Profile == null) return new TguiData();
        var selected = Profile.TraitPreferences.Contains(trait.ID);
        var candidate = selected ? Profile : Profile.WithTraitPreference(trait.ID, _prototypeManager);
        var available = TraitSelection.IsAvailable(trait, candidate, candidate.TraitPreferences,
            _prototypeManager, _cfgManager, TraitSelection.PreferredJob(candidate), out var reason);
        var status = TraitSelection.Evaluate(candidate, _prototypeManager, _cfgManager, TraitSelection.PreferredJob(candidate));
        return new TguiData().Bool("selected", selected).Bool("available", available).Bool("visible", true)
            .Bool("canSelect", selected || available && status.Valid).String("reason", reason.Length > 0 ? reason
                : !status.Valid ? string.Join("\n", status.Reasons) : "");
    }

    private bool CanSelectTguiTrait(TraitPrototype trait)
    {
        if (Profile == null) return false;
        var candidate = Profile.WithTraitPreference(trait.ID, _prototypeManager);
        return TraitSelection.Evaluate(candidate, _prototypeManager, _cfgManager, TraitSelection.PreferredJob(candidate)).Valid;
    }

    private string CompanyDataImage(CompanyPrototype company)
    {
        if (string.IsNullOrEmpty(company.Image)) return "";
        if (_companyWebImages.TryGetValue(company.ID, out var cached)) return cached;
        var image = "";
        try
        {
            using var stream = _resManager.ContentFileRead(new ResPath(company.Image));
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            if (buffer.Length <= 512 * 1024 && company.Image.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                image = "data:image/png;base64," + Convert.ToBase64String(buffer.ToArray());
        }
        catch (Exception) { /* Match native UI's optional company image. */ }
        _companyWebImages[company.ID] = image;
        return image;
    }

    /// <summary>All web actions edit the same draft and use the existing save/import/export handlers.</summary>
    public bool HandleTguiProfileAction(string action, string payload)
    {
        var handled = ApplyTguiAction(action, payload);
        // Keep separate edits in one update tick distinct. The publish path also catches
        // changes completed asynchronously by the portrait and tattoo editors.
        TrackDraft(action);
        if (handled && action == "marking-combine")
            _draft.SyncCombined(_combineMarkings);
        return handled;
    }

    private bool ApplyTguiAction(string action, string payload)
    {
        if (!TguiActionData.TryParse(payload, out var args)) return false;
        // The native fallback and separate catalog windows have their own lifetime.
        if (args!.TryInt("_editor", out var editor) && editor != _profileWeb?.Web.Presentation) return false;
        if (action == "window-maximize")
        {
            if (EditorWindow is not { } window || !bool.TryParse(args!.String("value"), out var maximized)) return false;
            if (window.Maximized != maximized) window.ToggleMaximize();
            PublishTguiProfile(); return true;
        }
        if (_requirements.TattoosBanned && action.StartsWith("tattoo-", StringComparison.Ordinal) && action != "tattoo-preview-direction")
        { _tattooStatus = Content.Shared._DeepLagoon.Tattoos.TattooAccess.BanMessage; PublishTguiProfile(); return false; }
        if (action == "catalog-open") return OpenCatalog(args!.String("kind") ?? "");
        if (action == "catalog-close") { CloseCatalog(); return true; }
        if (action == "preview-occluded")
        {
            _tguiHost?.SetPreviewOccluded(args!.String("value") == "true");
            return true;
        }
        if (action.StartsWith("color-picker-", StringComparison.Ordinal)) return HandleColorPicker(action, args!);
        if (action == "preview-bounds")
            return ArrangeStage(args!);
        if (action.StartsWith("tattoo-", StringComparison.Ordinal)
            && action != "tattoo-preview-direction" && action != "tattoo-remove" && action != "tattoo-clear" && action != "tattoo-export"
            && !_cfgManager.GetCVar(Content.Shared._DeepLagoon.Tattoos.TattooCVars.Enabled))
        { _tattooStatus = "Нанесение татуировок выключено в настройках."; PublishTguiProfile(); return false; }
        if (action is "tattoo-export" or "tattoo-import")
        {
            if (_tattooFileBusy || Profile == null) return false;
            if (action == "tattoo-import" && args!.String("id") == "local")
            {
                if (!PrepareTattoo(args, Profile.Appearance.Tattoos, out var prepared))
                {
                    _tattooImportRevision++;
                    return false;
                }
                HandleTattooFileAction(action, prepared[^1], create: true);
                return true;
            }
            if (Profile.Appearance.Tattoos.FirstOrDefault(t => t.Id == args!.String("id")) is not { } selectedTattoo) return false;
            HandleTattooFileAction(action, selectedTattoo.Clone()); return true;
        }
        if (_tattooFileBusy && action.StartsWith("tattoo-", StringComparison.Ordinal)) return false;
        if (action == "tattoo-bake-chunk")
        {
            if (!_tattooEditor.ReceiveBakeChunk(args!, out var completed)) return false;
            if (completed == null) return true;
            args = completed; action = "tattoo-bake";
        }
        if (action == "icons") return _profileWeb != null && SendTguiIcons(_profileWeb, args!);
        if (action.StartsWith("setup/", StringComparison.Ordinal))
        {
            var accepted = NavigateSetup(action[6..], args!);
            PublishTguiProfile();
            return accepted;
        }
        if (Profile == null) return false;
        var value = args!.String("value") ?? "";
        var species = _prototypeManager.Index(Profile.Species);
        var valid = true;
        if (action.StartsWith("tattoo-", StringComparison.Ordinal))
        {
            if (action == "tattoo-bake") { HandleTattooBake(args!); return true; }
            if (action == "tattoo-preview-direction" && args!.TryInt("direction", out var tattooDirection) && tattooDirection is >= 0 and < 4)
            {
                _previewRotation = tattooDirection switch { 1 => Direction.North, 2 => Direction.East, 3 => Direction.West, _ => Direction.South };
                SetPreviewRotation(_previewRotation);
                return true;
            }
            if (Content.Client._DeepLagoon.Tattoos.TattooEditorData.TryApply(action, args!, Profile.Appearance.Tattoos, out var tattoos, out _tattooStatus))
            {
                var appearance = Profile.Appearance.Clone();
                appearance.Tattoos = tattoos;
                _appearanceRedo = null;
                Profile = Profile.WithCharacterAppearance(appearance);
                ReloadProfilePreview();
                SetDirty();
            }
            PublishTguiProfile();
            return true;
        }
        if (action.StartsWith("equipment/", StringComparison.Ordinal))
        {
            var equipmentAction = action[10..];
            var result = equipmentAction.StartsWith("backpack-", StringComparison.Ordinal)
                ? HandleBackpackEditorAction(equipmentAction, args)
                : _personalLoadoutEditor.HandleTguiAction(equipmentAction, args);
            if (result && equipmentAction == "job" && args.String("open") == "true")
            {
                for (var i = 0; i < TabContainer.ChildCount; i++)
                {
                    if (TabContainer.GetChild(i) != _personalLoadoutEditor)
                        continue;

                    TabContainer.CurrentTab = i;
                    break;
                }
            }

            PublishTguiProfile();
            return result;
        }
        switch (action)
        {
            case "appearance-undo":
            case "appearance-redo":
                if (!RestoreAppearanceSelection(action == "appearance-redo")) return false;
                break;
            case "plantigrade-legs":
                if (!bool.TryParse(value, out var straightLegs) || !SetPlantigradeLegs(straightLegs)) return false;
                break;
            case "blood-color-enabled":
                if (!bool.TryParse(value, out var customBlood) || !SetBloodColorOverride(customBlood)) return false;
                break;
            case "blood-color":
                if (value.Length != 7 || !Color.TryFromHex(value, out _)) return false;
                Profile = Profile.WithBloodColor(value);
                UpdateBloodColorControls();
                ReloadProfilePreview();
                break;
            case "body-feature": return HandleBodyCustomizationAction(args);
            case "speech-bubble-select":
                if (_tguiMode != "voice" || !args.TryInt("value", out var bubbleStyle) || !ChangeSpeechBubbleStyle(bubbleStyle))
                    return false;
                break;
            case "speech-bubble-preview":
                if (_tguiMode != "voice" || !CanCustomizeSpeechBubble()) return false;
                OpenSpeechBubblePreview(); break;
            case "speech-typing-select":
                if (_tguiMode != "voice" || value == null || !ChangeTypingIndicator(value)) return false;
                break;
            case "speech-typing-preview":
                if (_tguiMode != "voice") return false;
                OpenTypingIndicatorPreview(); break;
            case "speech-bark-use-species":
                if (_tguiMode != "voice" || !bool.TryParse(value, out var useSpecies) || !ChangeSpeciesSpeech(useSpecies))
                    return false;
                break;
            case "speech-bark-select":
                if (_tguiMode != "voice" || args.String("value") is not { } barkVoice || !ChangeSpeechBarkVoice(barkVoice))
                    return false;
                break;
            case "speech-bark-random":
                if (_tguiMode != "voice") return false;
                RandomizeSpeechBarkVoice(); break;
            case "speech-bark-change":
                if (_tguiMode != "voice" || args.String("field") is not { } barkField ||
                    !args.TryInt("value", out var barkValue) || !ChangeSpeechBark(barkField, barkValue))
                    return false;
                break;
            case "speech-bark-preview":
                if (_tguiMode != "voice") return false;
                PreviewSpeechBarks(); break;
            case "speech-bark-reset":
                if (_tguiMode != "voice") return false;
                ResetSpeechBarks(); break;
            case "headshot-library":
                ToggleHeadshotLibrary(); break;
            case "headshot-library-close":
                CloseHeadshotLibrary(); break;
            case "company-wiki":
                if (!_prototypeManager.TryIndex<CompanyPrototype>(value, out var wikiCompany) || !_companyManager.IsAllowed(wikiCompany.ID) ||
                    wikiCompany.Disabled) return false;
                UserInterfaceManager.GetUIController<GuidebookUIController>().OpenSource("company:" + wikiCompany.ID, fallback: WikiRoutingConfiguration.External(wikiCompany.WikiUrl)); break;
            case "appearance-setting":
                if (!_editorAppearance.Update(args.String("field") ?? "", value)) return false;
                _editorAppearance.Save(_resManager); break;
            case "appearance-reset":
                _editorAppearance = new CharacterEditorAppearance();
                _editorAppearance.Save(_resManager); break;
            case "select-tab":
                if (UnfinishedDrawing || _tattooFileBusy) return false;
                if (!args.TryInt("value", out var selectedTab) || selectedTab < 0 || selectedTab >= TabContainer.ChildCount) return false;
                TabContainer.CurrentTab = selectedTab; break;
            case "character-card":
                var displayedSpeciesName = Profile.CustomSpeciesName;
                if (string.IsNullOrEmpty(displayedSpeciesName) && _prototypeManager.TryIndex(Profile.Species, out var baseSpecies))
                    displayedSpeciesName = Loc.GetString(baseSpecies.Name);
                Content.Client._DeepLagoon.CharacterInfo.CharacterCardWindow.Open(PreviewDummy, Profile.Name, Profile.FlavorText, Profile.OocNotes, (byte)Profile.ERPConsent, (byte)Profile.NonConConsent, (byte)Profile.VoreConsent, CharacterSlot ?? -1, displayedSpeciesName); break;
            case "headshot-gallery":
                if (CharacterSlot is not { } gallerySlot || args.String("operation") is not { } operation || operation is not ("toggle" or "primary" or "delete")) return false;
                RefreshGallery(gallerySlot, operation, value); break;
            case "headshot-upload":
            case "headshot-add":
                if (CharacterSlot is not { } slot) return false;
                EnsureHeadshotPreview(slot, Profile.HeadshotId);
                var existingPreview = _headshotPreviews[slot];
                _headshotPreviews[slot] = (existingPreview.Id, existingPreview.Image, "Загрузка…");
                _entManager.System<Content.Client._DeepLagoon.CharacterInfo.HeadshotSystem>().Upload(slot, (bytes, mime, id, error) =>
                {
                    if (Disposed) return;
                    if (error.Length == 0 && id.Length > 0) RefreshGallery(slot);
                    var status = error.Length > 0 ? error : id.Length > 0 ? "Изображение сохранено на сервере." : "Загрузка отменена.";
                    if (error.Length == 0 && id.Length > 0) _headshotReads.Remove(slot);
                    _headshotPreviews[slot] = error.Length == 0 && id.Length > 0
                        ? (id, HeadshotImage(bytes, mime), status)
                        : (existingPreview.Id, existingPreview.Image, status);
                    if (CharacterSlot == slot)
                    {
                        if (error.Length == 0 && id.Length > 0)
                            TryRefreshServerFields();
                        PublishTguiProfile();
                    }
                }, action == "headshot-add", value); break;
            case "headshot-download":
                if (CharacterSlot is not { } downloadSlot) return false;
                _entManager.System<Content.Client._DeepLagoon.CharacterInfo.HeadshotSystem>().Download(downloadSlot); break;
            case "ooc":
                if (value.Length > HumanoidCharacterProfile.MaxDescLength) return false;
                Profile = Profile.WithOocNotes(value); SetDirty(); break;
            case "custom-species-name":
                Profile = Profile.WithCustomSpeciesName(value); SetDirty(); break;
            case "flavor":
                if (value.Length > HumanoidCharacterProfile.MaxDescLength) return false;
                OnFlavorTextChange(value); break;
            case "marking-toggle":
            case "marking-add":
            case "marking-remove":
            case "marking-color":
            case "marking-move":
            case "marking-side":
            case "marking-glow":
                if (!HandleTguiMarking(action, args, value)) return false;
                break;
#if DEBUG
            case "dev-select-tab":
                if (!args.TryInt("value", out var tab) || tab < 0 || tab >= TabContainer.ChildCount) return false;
                TabContainer.CurrentTab = tab; break;
#endif
            case "name": if (value.Length > HumanoidCharacterProfile.MaxNameLength) return false; SetName(value); break;
            case "random-name": RandomizeName(); break;
            case "random-all": RandomizeEverything(); break;
            case "save":
                if (!CanSaveDraft) return false;
                Save?.Invoke();
                break;
            case "draft-drawing":
                if (!args.TryInt("draftId", out var draft) || draft != _draftId) return false;
                UnfinishedDrawing = _tguiMode == "markings" && value == "true";
                return true;
            case "draft-end": _draft.EndGroup(); return true;
            case "draft-undo": return MoveDraft(false);
            case "draft-redo": return MoveDraft(true);
            case "reset": ResetToDefault(); break;
            case "import": ImportProfile(); break;
            case "export": ExportProfile(); break;
            case "export-image": ExportImage(); break;
            case "open-images": _resManager.UserData.OpenOsWindow(Content.Client.Sprite.ContentSpriteSystem.Exports); break;
            case "marking-combine":
                if (!_markingManager.Markings.Values.Any(option => MarkingCategoryKey(option) == value)) return false;
                _appearanceRedo = null;
                if (!_combineMarkings.Add(value))
                {
                    _combineMarkings.Remove(value);
                    DisableMarkingCombination(value);
                }
                break;
            case "preview-arousal":
                if (!CanPreviewArousal) return false;
                _previewGenitalAroused = !_previewGenitalAroused;
                ApplyPreviewArousal();
                break;
            case "clothes": if (_tguiMode == "markings") return false; ShowClothes.SetClickPressed(!ShowClothes.Pressed); ReloadPreview(); break;
            case "rotate":
                if (!args.TryInt("value", out var turn) || turn is not (-1 or 1)) return false;
                _previewRotation = (Direction)(((int)_previewRotation + (turn < 0 ? 6 : 2)) % 8);
                SetPreviewRotation(_previewRotation); break;
            case "preview-slots":
                _tguiSlotsOpen = value == "true";
                if (_tguiSlotsOpen)
                    OpenSlotPreview();
                else if (_pickerFields != null || _picker != null)
                {
                    ClearSlotPicker();
                    if (!_tguiPublishPending && _publishedEditorState != null && _profileWeb != null)
                        PublishEditorState(_publishedEditorState);
                }
                return true;
            case "preview-choices":
            case "preview-choices-close":
            case "preview-equip":
                return HandleSlotPicker(action, args);
            case "preview-slot":
                RefreshPersonalLoadouts();
                if (!_personalLoadoutEditor.SelectTguiSlot(PreviewDummy, value)) return false;
                break;
            case "preview-hand":
                RefreshPersonalLoadouts();
                if (!_personalLoadoutEditor.SelectTguiHand(value, _tguiMode == "equipment")) return false;
                break;
            case "preview-slot-remove":
                RefreshPersonalLoadouts();
                if (!_personalLoadoutEditor.RemoveTguiSlot(PreviewDummy, value)) return false;
                break;
            case "species":
                if (!_species.Any(s => s.ID == value)) return false;
                SetSpecies(value); UpdateAgeEdit(); UpdateSkinColor(); break;
            case "age":
                if (!args.TryInt("value", out var age) || age < species.MinAge || age > species.MaxAge) return false;
                SetAge(age); UpdateAgeEdit(); break;
            case "sex":
                if (!args.TryInt("value", out var sex) || !species.Sexes.Contains((Sex)sex)) return false;
                SetSex((Sex)sex); UpdateSexControls(); break;
            case "gender":
                if (!args.TryInt("value", out var gender) || !Enum.IsDefined((Gender)gender)) return false;
                SetGender((Gender)gender); UpdateGenderControls(); break;
            case "spawn":
                if (!args.TryInt("value", out var spawn) || (SpawnPriorityPreference)spawn is not (SpawnPriorityPreference.None or SpawnPriorityPreference.Apartment)) return false;
                SetSpawnPriority((SpawnPriorityPreference)spawn); UpdateSpawnPriorityControls(); break;
            case "height":
            case "width":
                if (!args.TryFloat("value", out var size) || size < 0.8f || size > 1.2f) return false;
                if (action == "height") { SetHeight(size); UpdateHeightControls(); } else { SetWidth(size); UpdateWidthControls(); }
                break;
            case "hair-style":
            case "beard-style":
                var beard = action == "beard-style";
                var category = beard ? MarkingCategories.FacialHair : MarkingCategories.Hair;
                var empty = beard ? HairStyles.DefaultFacialHairStyle : HairStyles.DefaultHairStyle;
                if (value != empty && (!_markingManager.Markings.TryGetValue(value, out var marking) || marking.MarkingCategory != category ||
                    !_markingManager.CanBeApplied(Profile.Species, Profile.Sex, marking, _prototypeManager, Profile.UnrestrictedMarkings))) return false;
                Profile = Profile.WithCharacterAppearance(beard ? Profile.Appearance.WithFacialHairStyleName(value) : Profile.Appearance.WithHairStyleName(value));
                ReloadProfilePreview(); break;
            case "hair-color":
            case "beard-color":
            case "eye-color":
            case "skin-color":
                if (value.Length != 7 || value[0] != '#') return false;
                Color color;
                try { color = Color.FromHex(value); } catch (Exception) { return false; }
                if (action == "hair-color" || action == "beard-color")
                {
                    var layer = action == "hair-color" ? HumanoidVisualLayers.Hair : HumanoidVisualLayers.FacialHair;
                    if (_markingManager.MustMatchSkin(Profile.Species, layer, out _, _prototypeManager)) return false;
                    Profile = Profile.WithCharacterAppearance(action == "hair-color" ? Profile.Appearance.WithHairColor(color) : Profile.Appearance.WithFacialHairColor(color));
                    ReloadProfilePreview();
                }
                else if (action == "eye-color")
                {
                    Profile = Profile.WithCharacterAppearance(Profile.Appearance.WithEyeColor(color)); UpdateEyePickers(); ReloadProfilePreview();
                }
                else
                {
                    if (species.SkinColoration == HumanoidSkinColor.HumanToned)
                        Skin.Value = SkinColor.HumanSkinToneFromColor(color);
                    else _rgbSkinColorSelector.Color = color;
                    OnSkinColorOnValueChanged();
                }
                break;
            case "skin-tone":
                if (species.SkinColoration != HumanoidSkinColor.HumanToned || !args.TryFloat("value", out var tone) || tone < 0 || tone > 100) return false;
                Skin.Value = tone; OnSkinColorOnValueChanged(); break;
            case "erp":
            case "noncon":
            case "vore":
                if (!args.TryInt("value", out var consent) || !Enum.IsDefined((InteractionPanelConsent)consent)) return false;
                var consentCategory = action == "erp" ? InteractionPanelCategory.Erotic : action == "noncon" ? InteractionPanelCategory.NonCon : InteractionPanelCategory.Vore;
                Profile = Profile.WithInteractionPanelConsent(consentCategory, (InteractionPanelConsent)consent); UpdateInteractionPanelPreferences(); SetDirty(); break;
            case "physiology":
                if (args.String("id") is not { } physiologyId || !args.TryFloat("value", out var physiologyValue) || !float.IsFinite(physiologyValue)) return false;
                Profile = Profile.WithArousalPreferences(Profile.ArousalPreferences.WithOption(physiologyId, physiologyValue));
                SetDirty(); break;
            case "job":
                if (args.String("id") is not { } jobId || !_prototypeManager.TryIndex<JobPrototype>(jobId, out var job) || !job.SetPreference ||
                    !_requirements.IsAllowed(job, CharacterDraftHistory.Selected(_preferencesManager.Preferences), out _) ||
                    !args.TryInt("value", out var priority) || !Enum.IsDefined((JobPriority)priority)) return false;
                if ((JobPriority)priority == JobPriority.High)
                    foreach (var (id, previous) in Profile.JobPriorities.ToArray())
                        if (id != jobId && previous == JobPriority.High) Profile = Profile.WithJobPriority(id, JobPriority.Medium);
                Profile = Profile.WithJobPriority(jobId, (JobPriority)priority); UpdateJobPriorities(); ReloadPreview(); break;
            case "unavailable":
                if (!args.TryInt("value", out var unavailable) || !Enum.IsDefined((PreferenceUnavailableMode)unavailable)) return false;
                Profile = Profile.WithPreferenceUnavailable((PreferenceUnavailableMode)unavailable); PreferenceUnavailableButton.SelectId(unavailable); SetDirty(); break;
            case "trait":
                if (args.String("id") is not { } traitId || !_prototypeManager.TryIndex<TraitPrototype>(traitId, out var trait)) return false;
                if (Profile.TraitPreferences.Contains(trait.ID)) Profile = Profile.WithoutTraitPreference(trait.ID, _prototypeManager);
                else { if (!CanSelectTguiTrait(trait)) return false; Profile = Profile.WithTraitPreference(trait.ID, _prototypeManager); }
                RefreshTraits(); RefreshAppearanceAccess(); break;
            case "clear-traits": Profile = Profile.WithoutAllTraitPreferences(); RefreshTraits(); RefreshAppearanceAccess(); break;
            case "company":
                if (!_prototypeManager.TryIndex<CompanyPrototype>(value, out var company) || company.Disabled || !_companyManager.IsAllowed(company.ID)) return false;
                Profile = Profile.WithCompany(value); UpdateCompanyControls(); ReloadPreview(); break;
            case "species-guide":
                OnSpeciesInfoButtonPressed(null!); break;
            case "job-guide":
                if (args.String("id") is not { } guideJob || !_prototypeManager.TryIndex<JobPrototype>(guideJob, out var guideProto)) return false;
                UserInterfaceManager.GetUIController<GuidebookUIController>().OpenSource("job:" + guideProto.ID, guideProto.Guides?.Select(id => id.ToString())); break;
            default: valid = false; break;
        }
        if (valid) PublishTguiProfile();
        return valid;
    }

    private bool HandleTguiMarking(string action, TguiActionData args, string value)
    {
        if (Profile == null) return false;
        if (action != "marking-color") CloseColorPicker();
        var list = Profile.Appearance.Markings.Select(m => new Marking(m)).ToList();
        var points = _prototypeManager.Index(Profile.Species).MarkingPoints;
        if (action is "marking-add" or "marking-toggle")
        {
            CloseColorPicker();
            if (!_markingManager.Markings.TryGetValue(value, out var prototype) || prototype.MarkingCategory is MarkingCategories.Hair or MarkingCategories.FacialHair ||
                prototype.EditorHidden || !_markingManager.CanBeApplied(Profile.Species, Profile.Sex, prototype, _prototypeManager, Profile.UnrestrictedMarkings)) return false;
            if (action == "marking-toggle" && SelectedPair(list, prototype).FirstOrDefault() is { } current)
            {
                list.RemoveAll(member => PairParts(prototype).Any(part => part.ID == member.MarkingId));
            }
            else if (!TrySelectTguiMarking(list, prototype, points)) return false;
        }
        else
        {
            if (!args.TryInt("index", out var index) || index < 0 || index >= list.Count) return false;
            var marking = list[index];
            if (action == "marking-remove")
            {
                if (!_markingManager.TryGetMarking(marking, out var removed)) return false;
                list.RemoveAll(member => PairParts(removed).Any(part => part.ID == member.MarkingId));
            }
            else if (action == "marking-side")
            {
                if (value is not ("left" or "right" or "both") || !_markingManager.TryGetMarking(marking, out var definition)
                    || _markingManager.EditorMirror(definition) == null) return false;
                list.RemoveAll(member => PairParts(definition).Any(part => part.ID == member.MarkingId));
                if (!TrySelectTguiMarking(list, CanonicalMarking(definition), points, value, marking)) return false;
            }
            else if (action == "marking-glow")
            {
                if (!CanUseMarkingGlow || !_markingManager.TryGetMarking(marking, out var definition) || !definition.CanGlow
                    || !args.TryInt("layer", out var layer) || layer < 0 || layer >= marking.MarkingColors.Count) return false;
                var glow = !marking.IsUnshaded(layer);
                foreach (var member in SelectedPair(list, definition))
                    if (layer < member.MarkingColors.Count) member.SetUnshaded(layer, glow);
            }
            else if (action == "marking-move")
            {
                if (!args.TryInt("value", out var direction) || direction is not (-1 or 1)
                    || !MoveTguiMarking(list, marking, direction)) return false;
            }
            else
            {
                if (!_markingManager.TryGetMarking(marking, out var prototype) || prototype.ForcedColoring || _markingManager.MustMatchSkin(Profile.Species, prototype.BodyPart, out _, _prototypeManager) ||
                    !args.TryInt("layer", out var layer) || layer < 0 || layer >= marking.MarkingColors.Count || !Color.TryFromHex(value, out var color)) return false;
                marking.SetColor(layer, color);
                foreach (var member in SelectedPair(list, prototype))
                    if (layer < member.MarkingColors.Count) member.SetColor(layer, color);
            }
        }
        RestoreTguiBodyMarkings(list, points);
        var updated = new MarkingSet(list, points, _markingManager, _prototypeManager, Profile.UnrestrictedMarkings);
        updated.EnsureSpecies(Profile.Species, Profile.Appearance.SkinColor, _markingManager, _prototypeManager, Profile.UnrestrictedMarkings);
        updated.EnsureSexes(Profile.Sex, _markingManager);
        OnMarkingChange(updated);
        return true;
    }

    private bool SendTguiIcons(TguiPanel target, TguiActionData args)
    {
        if (args.String("ids") is not { } ids || Profile == null) return false;
        var keys = ids.Split(',').Distinct().Take(100);
        // A detached editor may still own a standalone catalogue window.
        // Its requests must not depend on the editor receiving FrameUpdate.
        if (target != _profileWeb)
            SendIconBatch(target, keys);
        else
        {
            foreach (var key in keys)
            {
                // A stale request is retried by useIcon only if still visible.
                if (_pendingIcons.Count >= 256)
                    _pendingIcons.Dequeue();
                _pendingIcons.Enqueue(key);
            }
        }
        return true;
    }

    private void SendIconBatch(TguiPanel target, IEnumerable<string> keys)
    {
        var icons = new List<TguiData>();
        foreach (var id in keys)
        {
            var direction = id.StartsWith("side/", StringComparison.Ordinal) ? RsiDirection.East
                : id.StartsWith("back/", StringComparison.Ordinal) ? RsiDirection.North : RsiDirection.South;
            var key = direction == RsiDirection.South ? id : id[5..];
            if (key.StartsWith("marking/", StringComparison.Ordinal) &&
                _markingManager.Markings.TryGetValue(key[8..], out var marking))
            {
                // Request only the visible directions.
                icons.Add(new TguiData().String("id", id).Array("layers", marking.Sprites.Select(sprite =>
                {
                    var url = direction != RsiDirection.South && sprite is SpriteSpecifier.Rsi rsi
                        ? _tguiImages.DirectionalFrame(rsi.RsiPath, rsi.RsiState, direction)
                        : _tguiImages.Frame(sprite);
                    return new TguiData().String("url", url).String("color", "#ffffff");
                })));
            }
            else if (id.StartsWith("item/", StringComparison.Ordinal) && _prototypeManager.TryIndex<EntityPrototype>(id[5..], out _))
                icons.Add(new TguiData().String("id", id).Array("layers", _tguiImages.Item(id[5..])));
            else
                icons.Add(new TguiData().String("id", id).Array("layers", Enumerable.Empty<TguiData>()));
        }
        target.Web.Send("update", new TguiData().Object("data", new TguiData().Object("iconBatch", new TguiData().Array("icons", icons))).ToString());
    }

}
