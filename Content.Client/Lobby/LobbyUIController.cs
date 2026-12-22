using System.Linq;
using Content.Client._Mono.Company; // Mono
using Content.Client.Guidebook;
using Content.Client.Humanoid;
using Content.Client.Inventory;
using Content.Client.Lobby.UI;
using Content.Client.Players.PlayTimeTracking;
using Content.Client.Station;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._Mono.Company;
using Content.Shared.CCVar;
using Content.Shared.Clothing;
using Content.Shared.GameTicking;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Traits;
using Robust.Client.Player;
using Robust.Client.ResourceManagement;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controllers;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client.Lobby;

public sealed partial class LobbyUIController : UIController, IOnStateEntered<LobbyState>, IOnStateExited<LobbyState>
{
    [Dependency] private IClientPreferencesManager _preferencesManager = default!;
    [Dependency] private IConfigurationManager _configurationManager = default!;
    [Dependency] private IFileDialogManager _dialogManager = default!;
    [Dependency] private ILogManager _logManager = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private IResourceCache _resourceCache = default!;
    [Dependency] private IStateManager _stateManager = default!;
    [Dependency] private JobRequirementsManager _requirements = default!;
    [Dependency] private MarkingManager _markings = default!;
    [Dependency] private CompanyManager _companyManager = default!; // Mono
    [UISystemDependency] private readonly Content.Client._DeepLagoon.Currency.LagoonCoinSystem _lagoonCoins = default!;
    [UISystemDependency] private readonly HumanoidAppearanceSystem _humanoid = default!;
    [UISystemDependency] private readonly ClientInventorySystem _inventory = default!;
    [UISystemDependency] private readonly StationSpawningSystem _spawn = default!;
    [UISystemDependency] private readonly GuidebookSystem _guide = default!;

    private CharacterSetupGui? _characterSetup;
    private CharacterEditorWindow? _editorWindow;
    private HumanoidProfileEditor? _profileEditor;
    private StartingEquipmentReviewWindow? _equipmentReview;
    private CharacterSetupGuiSavePanel? _savePanel;

    /// <summary>
    /// This is the characher preview panel in the chat. This should only update if their character updates.
    /// </summary>
    private LobbyCharacterPreviewPanel? PreviewPanel => GetLobbyPreview();

    /// <summary>
    /// This is the modified profile currently being edited.
    /// </summary>
    private HumanoidCharacterProfile? EditedProfile => _profileEditor?.Profile;

    private int? EditedSlot => _profileEditor?.CharacterSlot;

    internal bool IsCharacterEditorOpen => _editorWindow is { IsOpen: true };

    public override void Initialize()
    {
        base.Initialize();
        _prototypeManager.PrototypesReloaded += OnProtoReload;
        _preferencesManager.OnServerDataLoaded += PreferencesDataLoaded;
        _requirements.Updated += OnRequirementsUpdated;

        _configurationManager.OnValueChanged(CCVars.FlavorText, args =>
        {
            _profileEditor?.RefreshFlavorText();
        });

        _configurationManager.OnValueChanged(CCVars.GameRoleTimers, _ => RefreshProfileEditor());

        _configurationManager.OnValueChanged(CCVars.GameRoleWhitelist, _ => RefreshProfileEditor());
    }

    private bool _coinsSubscribed;

    /// <summary>
    /// Subscribe once to the account's Lagoon Coin balance updates.
    /// </summary>
    private void EnsureCoinSubscription()
    {
        if (!_coinsSubscribed)
        {
            _lagoonCoins.BalanceUpdated += OnLagoonCoinBalanceUpdated;
            _coinsSubscribed = true;
        }
    }

    private void OnLagoonCoinBalanceUpdated(long balance) => UpdateCoinDisplay();

    /// <summary>
    /// Update the lobby's numeric counter without parsing localized display text.
    /// </summary>
    private void UpdateCoinDisplay()
    {
        if (PreviewPanel == null)
            return;

        PreviewPanel.SetLagoonCoinBalance(_lagoonCoins.Balance);
    }

    private LobbyCharacterPreviewPanel? GetLobbyPreview()
    {
        if (_stateManager.CurrentState is LobbyState lobby)
        {
            return lobby.Lobby?.CharacterPreview;
        }

        return null;
    }

    private void OnRequirementsUpdated()
    {
        if (_profileEditor != null)
        {
            _profileEditor.RefreshAntags();
            _profileEditor.RefreshJobs();
            _profileEditor.RefreshTguiRequirements();
        }
    }

    private void OnProtoReload(PrototypesReloadedEventArgs obj)
    {
        if (_profileEditor != null)
        {
            if (obj.WasModified<AntagPrototype>())
            {
                _profileEditor.RefreshAntags();
            }

            if (obj.WasModified<JobPrototype>() ||
                obj.WasModified<DepartmentPrototype>())
            {
                _profileEditor.RefreshJobs();
            }

            if (obj.WasModified<LoadoutPrototype>() ||
                obj.WasModified<LoadoutGroupPrototype>() ||
                obj.WasModified<RoleLoadoutPrototype>())
            {
                _profileEditor.RefreshLoadouts();
            }

            if (obj.WasModified<SpeciesPrototype>())
            {
                _profileEditor.RefreshSpecies();
            }

            if (obj.WasModified<TraitPrototype>())
            {
                _profileEditor.RefreshTraits();
            }
        }
    }

    private void PreferencesDataLoaded()
    {
        PreviewPanel?.SetLoaded(true);

        if (_stateManager.CurrentState is not LobbyState)
            return;

        RefreshLobbyPreview();
        if (_editorWindow is not { IsOpen: true })
            return;

        if (_profileEditor?.TryRefreshServerFields() == true)
        {
            _characterSetup?.ReloadCharacterPickers();
            return;
        }

        _savePanel?.Close();
        BindCharacterEditor();
    }

    public void OnStateEntered(LobbyState state)
    {
        PreviewPanel?.SetLoaded(_preferencesManager.ServerDataLoaded);
        RefreshLobbyPreview();

        EnsureCoinSubscription();
        _lagoonCoins.RequestBalance();
    }

    public void OnStateExited(LobbyState state)
    {
        CloseEquipmentReview();
        PreviewPanel?.SetLoaded(false);
        _savePanel?.Dispose();
        _savePanel = null;
        _editorWindow?.Dispose();
        _editorWindow = null;

        _characterSetup = null;
        _profileEditor = null;
    }

    /// <summary>
    /// Reloads every single character setup control.
    /// </summary>
    public void ReloadCharacterSetup()
    {
        RefreshLobbyPreview();
        BindCharacterEditor();
    }

    private void BindCharacterEditor(bool open = false)
    {
        var (characterGui, profileEditor) = EnsureGui();
        if (open)
        {
            // Start the local document only on an explicit open. CEF can read the
            // interface while the client prepares the catalog and dressed preview.
            _editorWindow?.ShowEditor();
            profileEditor.StartEditorDocument();
        }
        characterGui.ReloadCharacterPickers();
        var selected = CharacterDraftHistory.Selected(_preferencesManager.Preferences);
        profileEditor.SetProfile(selected, selected == null ? null : _preferencesManager.Preferences?.SelectedCharacterIndex);
    }

    public void OpenCharacterEditor()
    {
        if (_editorWindow is { IsOpen: true }) { _editorWindow.MoveToFront(); return; }
        BindCharacterEditor(open: true);
    }

    public void OpenEquipmentReview(StartingEquipmentReviewEvent review, Action<StartingEquipmentReviewReply> reply)
    {
        CloseEquipmentReview();
        if (_preferencesManager.Preferences is not { } preferences ||
            preferences.SelectedCharacterIndex != review.CharacterSlot || preferences.SelectedCharacter is not HumanoidCharacterProfile profile ||
            !_prototypeManager.TryIndex<JobPrototype>(review.Job, out var job))
        {
            reply(new StartingEquipmentReviewReply(review.Request, join: false));
            return;
        }

        _equipmentReview = new StartingEquipmentReviewWindow(review, profile, job, _playerManager.LocalSession,
            draft => LoadProfileEntity(draft, job, false), reply);
        _equipmentReview.OpenCentered();
    }

    public void CloseEquipmentReview()
    {
        if (_equipmentReview is { Disposed: false } window)
            window.Dismiss();
        _equipmentReview = null;
    }

    /// <summary>
    /// Refreshes the character preview in the lobby chat.
    /// </summary>
    private void RefreshLobbyPreview()
    {
        if (PreviewPanel == null)
            return;

        // Get selected character, load it, then set it
        if (CharacterDraftHistory.Selected(_preferencesManager.Preferences) is not { } humanoid)
        {
            PreviewPanel.SetSprite(EntityUid.Invalid);
            PreviewPanel.SetSummaryText(string.Empty);
            PreviewPanel.SetBankBalance(null);
            PreviewPanel.SetCompanyText(string.Empty); // Company Display
            return;
        }

        // Verify company exists, if not set it to "None"
        if (!string.IsNullOrEmpty(humanoid.Company) &&
            humanoid.Company != "None" &&
            !_prototypeManager.HasIndex<CompanyPrototype>(humanoid.Company))
        {
            // Create a new profile with the company set to "None"
            humanoid = humanoid.WithCompany("None");

            // Update the character in preferences
            if (_preferencesManager.Preferences != null)
            {
                _preferencesManager.UpdateCharacter(humanoid, _preferencesManager.Preferences.SelectedCharacterIndex);
            }
        }

        var dummy = LoadProfileEntity(humanoid, null, true);
        PreviewPanel.SetSprite(dummy);
        PreviewPanel.SetSummaryText(humanoid.Summary);
        PreviewPanel.SetBankBalance(humanoid.BankBalance);

        // Company Display
        var companyId = humanoid.Company;
        if (_prototypeManager.TryIndex<CompanyPrototype>(companyId, out var company))
        {
            PreviewPanel.SetCompanyText($"[color=white]Company:[/color] [color={company.Color.ToHex()}]{company.Name}[/color]");
        }
        else
        {
            PreviewPanel.SetCompanyText($"[color=white]Company:[/color] [color=yellow]{companyId}[/color]");
        }

        EnsureCoinSubscription();
        _lagoonCoins.RequestBalance();
        UpdateCoinDisplay();
    }

    private void RefreshProfileEditor()
    {
        _profileEditor?.RefreshAntags();
        _profileEditor?.RefreshJobs();
        _profileEditor?.RefreshLoadouts();
    }

    private void SaveProfile()
    {
        DebugTools.Assert(EditedProfile != null);

        if (EditedProfile == null || EditedSlot == null)
            return;

        var preferences = _preferencesManager.Preferences;
        if (preferences?.SelectedCharacterIndex != EditedSlot || CharacterDraftHistory.Selected(preferences) is not { } saved)
            return;

        _preferencesManager.UpdateCharacter(CharacterDraftHistory.WithServerFields(EditedProfile, saved), EditedSlot.Value);
        ReloadCharacterSetup();
    }

    private void CloseProfileEditor()
    {
        if (_profileEditor == null)
            return;

        _profileEditor.SetProfile(null, null);
        _profileEditor.Visible = false;
        _editorWindow?.CloseConfirmed();

        if (_stateManager.CurrentState is LobbyState lobbyGui)
        {
            lobbyGui.SwitchState(LobbyGui.LobbyGuiState.Default);
        }
    }

    private void OpenSavePanel(int? switchTo = null)
    {
        if (_savePanel is { IsOpen: true })
            return;

        var panel = _savePanel = new CharacterSetupGuiSavePanel(_profileEditor?.EditorAppearanceState(), _profileEditor?.UnfinishedDrawing == true,
            nativeOnly: _profileEditor?.UsingNativeEditor == true, canSave: _profileEditor?.CanSaveDraft == true);

        void Continue()
        {
            if (switchTo is { } slot)
                SelectProfile(slot);
            else
                CloseProfileEditor();
        }

        panel.SaveRequested += () =>
        {
            if (panel != _savePanel || !panel.IsOpen) return;
            if (_profileEditor?.CanSaveDraft != true)
            {
                panel.Close();
                return;
            }
            SaveProfile();
            panel.Close();
            if (_profileEditor.IsDirty) return;

            Continue();
        };

        panel.DiscardRequested += () =>
        {
            if (panel != _savePanel || !panel.IsOpen) return;
            panel.Close();

            Continue();
        };

        panel.OpenCentered();
    }

    private void SelectProfile(int slot)
    {
        if (_preferencesManager.Preferences?.Characters.ContainsKey(slot) != true || slot == EditedSlot)
            return;

        _preferencesManager.SelectCharacter(slot);
        ReloadCharacterSetup();
    }

    private (CharacterSetupGui, HumanoidProfileEditor) EnsureGui()
    {
        if (_characterSetup != null && _profileEditor != null)
        {
            _characterSetup.Visible = true;
            _profileEditor.Visible = true;
            return (_characterSetup, _profileEditor);
        }

        _profileEditor = new HumanoidProfileEditor(
            _preferencesManager,
            _configurationManager,
            EntityManager,
            _dialogManager,
            _logManager,
            _playerManager,
            _prototypeManager,
            _resourceCache,
            _requirements,
            _markings,
            _companyManager); // Mono

        _profileEditor.OnOpenGuidebook += _guide.OpenHelp;

        _characterSetup = new CharacterSetupGui(_profileEditor);

        _editorWindow = new CharacterEditorWindow(_characterSetup);
        _characterSetup.CloseRequested += RequestCloseEditor;
        _editorWindow.CloseRequested += RequestCloseEditor;

        void RequestCloseEditor()
        {
            // Open the save panel if we have unsaved changes.
            if (_profileEditor.Profile != null && (_profileEditor.IsDirty || _profileEditor.UnfinishedDrawing))
            {
                OpenSavePanel();

                return;
            }

            // Reset sliders etc.
            CloseProfileEditor();
        }

        _profileEditor.Save += SaveProfile;

        _characterSetup.SelectCharacter += args =>
        {
            if (_savePanel is { IsOpen: true }) return;
            // TGUI resolves switches in NavigateSetup. The native picker uses the same
            // save/discard/cancel dialog as closing the editor.
            if (_profileEditor.UsingNativeEditor && (_profileEditor.IsDirty || _profileEditor.UnfinishedDrawing))
                OpenSavePanel(args);
            else
                SelectProfile(args);
        };

        _characterSetup.DeleteCharacter += args =>
        {
            _preferencesManager.DeleteCharacter(args);

            // Reload everything
            if (EditedSlot == args)
            {
                ReloadCharacterSetup();
            }
            else
            {
                // Only need to reload character pickers
                _characterSetup?.ReloadCharacterPickers();
            }
        };

        return (_characterSetup, _profileEditor);
    }

    #region Helpers

    // GetLoadoutOrDefault fills missing groups and resets points on an existing role.
    // A read for the preview or catalogue must leave the character draft untouched.
    internal static RoleLoadout PreviewLoadout(HumanoidCharacterProfile profile, string id,
        ICommonSession? session, IEntityManager entities, IPrototypeManager prototypes)
    {
        if (!profile.Loadouts.TryGetValue(id, out var stored))
            return profile.GetLoadoutOrDefault(id, session, profile.Species, entities, prototypes);

        var preview = stored.Clone();
        preview.SetDefault(profile, session, prototypes);
        return preview;
    }

    /// <summary>
    /// Applies the highest priority job's clothes to the dummy.
    /// </summary>
    public void GiveDummyJobClothesLoadout(EntityUid dummy, JobPrototype? jobProto, HumanoidCharacterProfile profile)
    {
        var job = jobProto ?? GetPreferredJob(profile);
        GiveDummyJobClothes(dummy, profile, job);

        if (_prototypeManager.HasIndex<RoleLoadoutPrototype>(LoadoutSystem.GetJobPrototype(job.ID)))
        {
            var loadout = PreviewLoadout(profile, LoadoutSystem.GetJobPrototype(job.ID),
                _playerManager.LocalSession, EntityManager, _prototypeManager);
            GiveDummyLoadout(dummy, loadout, profile.BankBalance);
        }
    }

    /// <summary>
    /// Gets the highest priority job for the profile.
    /// </summary>
    public JobPrototype GetPreferredJob(HumanoidCharacterProfile profile)
    {
        return _prototypeManager.Index<JobPrototype>(SharedGameTicker.PreferredEquipmentJob(profile));
    }

    // Both the doll and the hand picker spend the preview budget in spawn order.
    // Leave unaffordable selections in the draft in case the balance recovers.
    internal static IEnumerable<(ProtoId<LoadoutGroupPrototype> Group, LoadoutPrototype Item, PersonalLoadoutCustomization? Customization)>
        AffordableJobItems(RoleLoadout role, long balance, IPrototypeManager prototypes, PersonalLoadoutSystem system)
    {
        var groups = prototypes.Index(role.Role).Groups;
        foreach (var (group, choices) in role.SelectedLoadouts.OrderBy(entry => groups.IndexOf(entry.Key)))
        {
            foreach (var choice in choices)
            {
                if (!prototypes.TryIndex(choice.Prototype, out var item) || item.Price > balance ||
                    system.FullyUnequipped(item, role.UnequippedSlots))
                    continue;
                balance -= Math.Max(0, item.Price);
                yield return (group, item, choice.Customization);
            }
        }
    }

    private void GiveDummyLoadout(EntityUid uid, RoleLoadout role, long balance)
    {
        var system = EntityManager.System<PersonalLoadoutSystem>();
        foreach (var (_, item, customization) in AffordableJobItems(role, balance, _prototypeManager, system))
            _spawn.EquipStartingGear(uid, item, customization: customization, unequippedSlots: role.UnequippedSlots);
    }

    /// <summary>
    /// Applies the specified job's clothes to the dummy.
    /// </summary>
    public void GiveDummyJobClothes(EntityUid dummy, HumanoidCharacterProfile profile, JobPrototype job)
    {
        if (!_inventory.TryGetSlots(dummy, out var slots))
            return;
        var unequipped = EntityManager.System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>().UnequippedSlots(profile, job.ID);

        // Apply loadout
        if (profile.Loadouts.TryGetValue(job.ID, out var jobLoadout))
        {
            foreach (var loadouts in jobLoadout.SelectedLoadouts.Values)
            {
                foreach (var loadout in loadouts)
                {
                    if (!_prototypeManager.TryIndex(loadout.Prototype, out var loadoutProto))
                        continue;

                    // TODO: Need some way to apply starting gear to an entity and replace existing stuff coz holy fucking shit dude.
                    foreach (var slot in slots)
                    {
                        if (unequipped.Contains(slot.Name)) continue;
                        // Try startinggear first
                        if (_prototypeManager.TryIndex(loadoutProto.StartingGear, out var loadoutGear))
                        {
                            var itemType = ((IEquipmentLoadout)loadoutGear).GetGear(slot.Name);

                            if (_inventory.TryUnequip(dummy, slot.Name, out var unequippedItem, silent: true, force: true, reparent: false))
                            {
                                EntityManager.DeleteEntity(unequippedItem.Value);
                            }

                            if (itemType != string.Empty)
                            {
                                var item = EntityManager.SpawnEntity(itemType, MapCoordinates.Nullspace);
                                _inventory.TryEquip(dummy, item, slot.Name, true, true);
                            }
                        }
                        else
                        {
                            var itemType = ((IEquipmentLoadout)loadoutProto).GetGear(slot.Name);

                            if (_inventory.TryUnequip(dummy, slot.Name, out var unequippedItem, silent: true, force: true, reparent: false))
                            {
                                EntityManager.DeleteEntity(unequippedItem.Value);
                            }

                            if (itemType != string.Empty)
                            {
                                var item = EntityManager.SpawnEntity(itemType, MapCoordinates.Nullspace);
                                _inventory.TryEquip(dummy, item, slot.Name, true, true);
                            }
                        }
                    }
                }
            }
        }

        if (!_prototypeManager.TryIndex(job.StartingGear, out var gear))
            return;

        foreach (var slot in slots)
        {
            if (unequipped.Contains(slot.Name)) continue;
            var itemType = ((IEquipmentLoadout)gear).GetGear(slot.Name);

            if (_inventory.TryUnequip(dummy, slot.Name, out var unequippedItem, silent: true, force: true, reparent: false))
            {
                EntityManager.DeleteEntity(unequippedItem.Value);
            }

            if (itemType != string.Empty)
            {
                var item = EntityManager.SpawnEntity(itemType, MapCoordinates.Nullspace);
                _inventory.TryEquip(dummy, item, slot.Name, true, true);
            }
        }
    }

    // These are preview dolls in nullspace. Never edit the draft or its equipped slots.
    private static readonly string[] FaceSlots = { "head", "mask", "eyes" };

    internal bool HasFaceEquipment(EntityUid doll)
    {
        foreach (var slot in FaceSlots)
            if (_inventory.TryGetSlotEntity(doll, slot, out _)) return true;
        return false;
    }

    internal void UncoverPreviewFace(EntityUid doll)
    {
        foreach (var slot in FaceSlots)
            if (_inventory.TryUnequip(doll, slot, out var item, silent: true, force: true, reparent: false))
                EntityManager.DeleteEntity(item.Value);
    }

    /// <summary>Loads the profile onto a dummy entity.</summary>
    public EntityUid LoadProfileEntity(HumanoidCharacterProfile? humanoid, JobPrototype? job, bool jobClothes)
    {
        EntityUid dummyEnt;

        EntProtoId? previewEntity = null;
        if (humanoid != null && jobClothes)
        {
            job ??= GetPreferredJob(humanoid);

            previewEntity = job.JobPreviewEntity ?? (EntProtoId?)job?.JobEntity;
        }

        if (previewEntity != null)
        {
            // Special type like borg or AI, do not spawn a human just spawn the entity.
            dummyEnt = EntityManager.SpawnEntity(previewEntity, MapCoordinates.Nullspace);
            return dummyEnt;
        }
        else if (humanoid is not null)
        {
            var dummy = _prototypeManager.Index<SpeciesPrototype>(humanoid.Species).DollPrototype;
            dummyEnt = EntityManager.SpawnEntity(dummy, MapCoordinates.Nullspace);
        }
        else
        {
            dummyEnt = EntityManager.SpawnEntity(_prototypeManager.Index<SpeciesPrototype>(SharedHumanoidAppearanceSystem.DefaultSpecies).DollPrototype, MapCoordinates.Nullspace);
        }

        _humanoid.LoadProfile(dummyEnt, humanoid);

        if (humanoid != null && jobClothes)
        {
            DebugTools.Assert(job != null);

            GiveDummyJobClothesLoadout(dummyEnt, job, humanoid);
        }

        if (humanoid != null && jobClothes)
            EntityManager.System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutEquipSystem>().Apply(dummyEnt, humanoid, (job ?? GetPreferredJob(humanoid)).ID, _playerManager.LocalSession, preview: true);
        return dummyEnt;
    }

    #endregion
}
