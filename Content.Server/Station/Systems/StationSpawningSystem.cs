using Content.Server.Access.Systems;
using Content.Server.CartridgeLoader;
using Content.Server.Implants;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Shared.Implants.Components;
using Content.Server.Humanoid;
using Content.Server.IdentityManagement;
using Content.Server.Mind.Commands;
using Content.Server.PDA;
using Content.Server.Station.Components;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.CCVar;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Clothing;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.DetailExaminable;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.PDA;
using Content.Shared.Preferences;
using Content.Shared.Speech;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Random;
using Content.Shared.Random.Helpers;
using Content.Shared.Roles;
using Content.Shared.Station;
using JetBrains.Annotations;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Utility;
using Content.Server.Spawners.Components;
using Content.Shared._NF.Bank.Components; // DeltaV
using Content.Server._Mono.Persistence; // Mono
using Content.Server._DeepLagoon.Loadouts;
using Content.Server._NF.Bank; // Frontier
using Content.Server.Preferences.Managers; // Frontier
using System.Linq;
using Content.Shared.NameIdentifier; // Frontier
using Content.Server._EinsteinEngines.Silicon.IPC;
using Content.Shared.Radio.Components; // Goobstation

namespace Content.Server.Station.Systems;

/// <summary>
/// Manages spawning into the game, tracking available spawn points.
/// Also provides helpers for spawning in the player's mob.
/// </summary>
[PublicAPI]
public sealed partial class StationSpawningSystem : SharedStationSpawningSystem
{
    [Dependency] private SharedAccessSystem _accessSystem = default!;
    [Dependency] private ActorSystem _actors = default!;
    [Dependency] private IdCardSystem _cardSystem = default!;
    [Dependency] private IConfigurationManager _configurationManager = default!;
    [Dependency] private HumanoidAppearanceSystem _humanoidSystem = default!;
    [Dependency] private IdentitySystem _identity = default!;
    [Dependency] private MetaDataSystem _metaSystem = default!;
    [Dependency] private PdaSystem _pdaSystem = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IDependencyCollection _dependencyCollection = default!; // Frontier
    [Dependency] private IServerPreferencesManager _preferences = default!; // Frontier
    [Dependency] private InternalEncryptionKeySpawner _internalEncryption = default!; // Goobstation

    [Dependency] private BankSystem _bank = default!; // Frontier
    [Dependency] private PersistentProfileSystem _persistence = default!; // Mono
    private bool _randomizeCharacters;

    /// <inheritdoc/>
    public override void Initialize()
    {
        base.Initialize();
        Subs.CVar(_configurationManager, CCVars.ICRandomCharacters, e => _randomizeCharacters = e, true);
    }

    /// <summary>
    /// Attempts to spawn a player character onto the given station.
    /// </summary>
    /// <param name="station">Station to spawn onto.</param>
    /// <param name="job">The job to assign, if any.</param>
    /// <param name="profile">The character profile to use, if any.</param>
    /// <param name="stationSpawning">Resolve pattern, the station spawning component for the station.</param>
    /// <param name="spawnPointType">Delta-V: Set desired spawn point type.</param>
    /// <param name="session">Frontier: The session associated with the character, if any.</param>
    /// <param name="deferStartingGear">Finish in-hand gear after placement and storage during PlayerSpawnCompleteEvent.</param>
    /// <returns>The resulting player character, if any.</returns>
    /// <exception cref="ArgumentException">Thrown when the given station is not a station.</exception>
    /// <remarks>
    /// This only spawns the character, and does none of the mind-related setup you'd need for it to be playable.
    /// </remarks>
    public EntityUid? SpawnPlayerCharacterOnStation(EntityUid? station, ProtoId<JobPrototype>? job, HumanoidCharacterProfile? profile, StationSpawningComponent? stationSpawning = null, SpawnPointType spawnPointType = SpawnPointType.Unset, ICommonSession? session = null, bool deferStartingGear = false) // Frontier: add session
    {
        if (station != null && !Resolve(station.Value, ref stationSpawning))
            throw new ArgumentException("Tried to use a non-station entity as a station!", nameof(station));

        // Delta-V: Set desired spawn point type.
        // Frontier: add session
        var ev = new PlayerSpawningEvent(job, profile, station, spawnPointType, session, deferStartingGear);

        RaiseLocalEvent(ev);
        DebugTools.Assert(ev.SpawnResult is { Valid: true } or null);
        if (ev.SpawnResult is { } spawned)
        {
            if (profile != null && job is { } jobId &&
                TryComp<DeferredStartingHandGearComponent>(spawned, out var hands) && hands.Assignments?.Count > 0 &&
                TryComp<DeferredStartingGearComponent>(spawned, out var storage))
            {
                var equipment = EntityManager.System<PersonalLoadoutEquipSystem>();
                foreach (var (item, custom) in equipment.UsableSelections(profile, jobId.Id, session))
                {
                    if (item.PersonalInhand)
                        for (var i = 0; i < item.PersonalItems.Count; i++)
                            hands.Items.Add(PersonalLoadoutEquipSystem.GetPersonalHandItem(item, i, custom));
                }
                storage.HandsApplied = true;
            }
            FinishDeferredInhandGear(spawned);
        }

        return ev.SpawnResult;
    }

    //TODO: Figure out if everything in the player spawning region belongs somewhere else.
    #region Player spawning helpers

    /// <summary>
    /// Spawns in a player's mob according to their job and character information at the given coordinates.
    /// Used by systems that need to handle spawning players.
    /// </summary>
    /// <param name="coordinates">Coordinates to spawn the character at.</param>
    /// <param name="job">Job to assign to the character, if any.</param>
    /// <param name="profile">Appearance profile to use for the character.</param>
    /// <param name="station">The station this player is being spawned on.</param>
    /// <param name="entity">The entity to use, if one already exists.</param>
    /// <param name="session">Frontier: The session associated with the entity, if one exists.</param>
    /// <returns>The spawned entity</returns>
    public EntityUid SpawnPlayerMob(
        EntityCoordinates coordinates,
        ProtoId<JobPrototype>? job,
        HumanoidCharacterProfile? profile,
        EntityUid? station,
        EntityUid? entity = null,
        ICommonSession? session = null,
        bool deferStartingGear = false) // Frontier
    {
        return TrySpawnPlayerMob(coordinates, job, profile, station, entity, session, deferStartingGear, null)!.Value;
    }

    internal EntityUid? TrySpawnPlayerMob(
        EntityCoordinates coordinates,
        ProtoId<JobPrototype>? job,
        HumanoidCharacterProfile? profile,
        EntityUid? station,
        EntityUid? entity,
        ICommonSession? session,
        bool deferStartingGear,
        Func<EntityUid, bool>? place)
    {
        _prototypeManager.TryIndex(job ?? string.Empty, out var prototype);
        RoleLoadout? loadout = null;
        HashSet<ProtoId<LoadoutPrototype>>? installations = null;

        // Need to get the loadout up-front to handle names if we use an entity spawn override.
        var jobLoadout = LoadoutSystem.GetJobPrototype(prototype?.ID);

        if (_prototypeManager.TryIndex(jobLoadout, out RoleLoadoutPrototype? roleProto))
        {
            profile?.Loadouts.TryGetValue(jobLoadout, out loadout);
            var hasSavedLoadout = loadout != null;

            // Set to default if not present
            if (loadout == null)
            {
                loadout = new RoleLoadout(jobLoadout);
                loadout.SetDefault(profile, _actors.GetSession(entity), _prototypeManager);
            }
            if (profile != null)
            {
                loadout = loadout.Clone();
                loadout.EnsureValid(profile, session, _dependencyCollection);
                if (deferStartingGear && hasSavedLoadout)
                    installations = PrepareInstallations(loadout, _prototypeManager);
            }
        }

        // If we're not spawning a humanoid, we're gonna exit early without doing all the humanoid stuff.
        if (prototype?.JobEntity != null)
        {
            DebugTools.Assert(entity is null);
            var jobEntity = Spawn(prototype.JobEntity, coordinates);
            MakeSentientCommand.MakeSentient(jobEntity, EntityManager);
            if (!TryPlace(jobEntity))
                return null;
            EntityManager.System<Content.Server._DeepLagoon.CrashRecovery.CrashRecoverySystem>()
                .PreparePlayerSpawn(jobEntity, session, profile);
            EntityManager.System<Content.Server._NF.Bank.BankSystem>().PreparePlayerSpawn(jobEntity, session, profile);
            if (profile != null)
            {
                EntityManager.System<Content.Shared.Chat.TypingIndicator.SharedTypingIndicatorSystem>()
                    .ApplyCharacterIndicator(jobEntity, profile.SpeechBarks.TypingIndicator);
                if (TryComp<SpeechComponent>(jobEntity, out var speech))
                    EntityManager.System<SpeechSystem>().ApplyCharacterSpeech((jobEntity, speech), profile.SpeechBarks, speech.SpeechSounds);
            }

            // Make sure custom names get handled, what is gameticker control flow whoopy.
            if (loadout != null)
            {
                EquipRoleName(jobEntity, loadout, roleProto!);
            }

            DoJobSpecials(job, jobEntity);
            _identity.QueueIdentityUpdate(jobEntity);
            return jobEntity;
        }

        string speciesId;
        if (_randomizeCharacters)
        {
            var weightId = _configurationManager.GetCVar(CCVars.ICRandomSpeciesWeights);
            var weights = _prototypeManager.Index<WeightedRandomSpeciesPrototype>(weightId);
            speciesId = weights.Pick(_random);
        }
        else if (profile != null)
        {
            speciesId = profile.Species;
        }
        else
        {
            speciesId = SharedHumanoidAppearanceSystem.DefaultSpecies;
        }

        if (!_prototypeManager.TryIndex<SpeciesPrototype>(speciesId, out var species))
            throw new ArgumentException($"Invalid species prototype was used: {speciesId}");

        entity ??= Spawn(species.Prototype, coordinates);
        if (!TryPlace(entity.Value))
            return null;

        // Bank payments below replace the cached profile. Bind the original slot first.
        EntityManager.System<Content.Server._DeepLagoon.CrashRecovery.CrashRecoverySystem>()
            .PreparePlayerSpawn(entity.Value, session, profile);
        EntityManager.System<Content.Server._NF.Bank.BankSystem>().PreparePlayerSpawn(entity.Value, session, profile);

        if (_randomizeCharacters)
        {
            profile = HumanoidCharacterProfile.RandomWithSpecies(speciesId);
        }



        var storageItems = new List<StartingGearStorageItem>();
        var handItems = new List<StartingGearHandItem>();
        if (loadout != null)
        {
            /// Frontier: overwriting EquipRoleLoadout
            //EquipRoleLoadout(entity.Value, loadout, roleProto!);
            long initialBankBalance = profile!.BankBalance; //Frontier
            var bankBalance = initialBankBalance; //Frontier
            bool hasBalance = false; // Frontier

            // Note: since this is stored per character, we don't have a cached
            //       reference for randomly generated characters.
            PlayerPreferences? prefs = null;
            if (session != null &&
                _preferences.TryGetCachedPreferences(session.UserId, out prefs) &&
                prefs.IndexOfCharacter(profile) != -1)
            {
                hasBalance = true;
            }

            // Plan the affordable selections first, then confirm payment before spawning purchased items.
            long plannedBalance = initialBankBalance;
            foreach (var group in loadout.SelectedLoadouts.OrderBy(x => roleProto!.Groups.FindIndex(e => e == x.Key)))
            {
                foreach (var item in group.Value)
                {
                    if (!_prototypeManager.TryIndex(item.Prototype, out var equipment) ||
                        EntityManager.System<PersonalLoadoutSystem>().FullyUnequipped(equipment, loadout.UnequippedSlots))
                        continue;
                    if (equipment.Price <= plannedBalance && (equipment.Price <= 0 || hasBalance))
                        plannedBalance -= Math.Max(0, equipment.Price);
                }
            }
            var totalCost = initialBankBalance - plannedBalance;
            long? paidBankBalance = null;
            var recovery = EntityManager.System<Content.Server._DeepLagoon.CrashRecovery.CrashRecoverySystem>();
            var recoveryPayment = session == null ? null : recovery.BeginProfilePurchase(session.UserId.UserId, totalCost);
            if (totalCost > 0 && !_bank.TryBankWithdraw(session!, prefs!, profile!, totalCost, out paidBankBalance, recoveryPayment))
                bankBalance = 0;
            using var recoverySpawnScope = recovery.SpawnPurchaseScope(paidBankBalance != null ? recoveryPayment : null);

            // Order loadout selections by the order they appear on the prototype.
            foreach (var group in loadout.SelectedLoadouts.OrderBy(x => roleProto!.Groups.FindIndex(e => e == x.Key)))
            {
                List<ProtoId<LoadoutPrototype>> equippedItems = new(); //Frontier - track purchased items (list: few items)
                foreach (var items in group.Value)
                {
                    if (!_prototypeManager.TryIndex(items.Prototype, out var loadoutProto))
                    {
                        Log.Error($"Unable to find loadout prototype for {items.Prototype}");
                        continue;
                    }

                    // Handle any extra data here.
                    if (EntityManager.System<PersonalLoadoutSystem>().FullyUnequipped(loadoutProto, loadout.UnequippedSlots))
                    {
                        // An explicitly empty slot satisfies the user's choice;
                        // do not charge for removed gear or restore a fallback.
                        equippedItems.Add(loadoutProto.ID);
                        continue;
                    }

                    //Frontier - we handle bank stuff so we are wrapping each item spawn inside our own cached check.
                    //If the user's preferences haven't been loaded, only give them free items or fallbacks.
                    //This way, we will spawn every item we can afford in the order that they were originally sorted.
                    if (loadoutProto.Price <= bankBalance && (loadoutProto.Price <= 0 || hasBalance))
                    {
                        bankBalance -= int.Max(0, loadoutProto.Price); // Treat negatives as zero.
                        var firstStorageItem = storageItems.Count;
                        EquipStartingGear(entity.Value, loadoutProto, raiseEvent: false, customization: items.Customization,
                            unequippedSlots: loadout.UnequippedSlots, deferredStorage: storageItems, deferredInhand: handItems);
                        // Mark the issued item only after payment. Never scan the character's other belongings.
                        if (installations?.Contains(items.Prototype) == true && storageItems.Count == firstStorageItem + 1)
                            storageItems[firstStorageItem] = storageItems[firstStorageItem] with { InstallOnSpawn = true };
                        equippedItems.Add(loadoutProto.ID);

                        // Add support for IPC encryption keys from loadout headsets
                        if (HasComp<EncryptionKeyHolderComponent>(entity.Value))
                        {
                            _internalEncryption.TryInsertEncryptionKey(entity.Value, loadoutProto); // Removed EntityManager
                        }
                    }
                }

                // If a character cannot afford their current job loadout, ensure they have fallback items for mandatory categories.
                if (_prototypeManager.TryIndex(group.Key, out var groupPrototype) &&
                    equippedItems.Count < groupPrototype.MinLimit)
                {
                    foreach (var fallback in groupPrototype.Fallbacks)
                    {
                        // Do not duplicate items in loadout
                        if (equippedItems.Contains(fallback))
                        {
                            continue;
                        }

                        if (!_prototypeManager.TryIndex(fallback, out var loadoutProto))
                        {
                            Log.Error($"Unable to find loadout prototype for fallback {fallback}");
                            continue;
                        }

                        if (!loadoutProto.IsFree)
                            continue;

                        // Validate effects against the current character.
                        if (!loadout.IsValid(profile!, _actors.GetSession(entity!), fallback, _dependencyCollection, out var _))
                        {
                            continue;
                        }

                        EquipStartingGear(entity.Value, loadoutProto, raiseEvent: false, unequippedSlots: loadout.UnequippedSlots,
                            deferredStorage: storageItems, deferredInhand: handItems);
                        equippedItems.Add(fallback);

                        // Add support for IPC encryption keys from loadout headsets
                        if (HasComp<EncryptionKeyHolderComponent>(entity.Value))
                        {
                            _internalEncryption.TryInsertEncryptionKey(entity.Value, loadoutProto); // Removed EntityManager
                        }

                        // Minimum number of items equipped, no need to load more prototypes.
                        if (equippedItems.Count >= groupPrototype.MinLimit)
                            break;
                    }
                }
            }

            // Frontier: do not re-equip roleLoadout, make sure we equip job startingGear,
            // and deduct loadout costs from a bank account if we have one.
            if (prototype?.StartingGear is not null)
            {
                EquipStartingGear(entity.Value, prototype.StartingGear, raiseEvent: false, unequippedSlots: loadout.UnequippedSlots,
                    deferredStorage: storageItems, deferredInhand: handItems);

                // Add support for IPC encryption keys from job starting gear headsets
                if (HasComp<EncryptionKeyHolderComponent>(entity.Value) &&
                    _prototypeManager.TryIndex(prototype.StartingGear, out var startingGearProto))
                {
                    _internalEncryption.TryInsertEncryptionKey(entity.Value, startingGearProto);
                }
            }

            var bankComp = EnsureComp<BankAccountComponent>(entity.Value);

            if (paidBankBalance != null)
                _bank.SetConfirmedBankBalance(entity.Value, paidBankBalance.Value);
            /// End Frontier: overwriting EquipRoleLoadout
        }

        // Mono start
        if (profile != null)
            _persistence.LoadPersistentData(entity.Value, profile, session);
        // Mono end

        var contents = loadout?.BackpackLayout.Count > 0 ? new StartingContainerContents() : null;
        if (deferStartingGear && (handItems.Count > 0 || loadout?.HandAssignments.Count > 0))
        {
            var hands = EnsureComp<DeferredStartingHandGearComponent>(entity.Value);
            hands.Items = handItems;
            hands.Assignments = loadout?.HandAssignments;
        }
        else if (!deferStartingGear)
            FinishStartingGearHands(entity.Value, handItems, loadout?.HandAssignments, contents);

        // For a player joining the round, personal gear may replace these containers.
        if (deferStartingGear)
        {
            var deferred = EnsureComp<DeferredStartingGearComponent>(entity.Value);
            deferred.Items = storageItems;
            deferred.Layout = loadout?.BackpackLayout;
            deferred.Contents = contents;
            deferred.Profile = profile;
        }
        else
            FinishStartingGear(entity.Value, storageItems, loadout?.BackpackLayout, contents, profile);

        if (profile != null)
        {
            // Frontier: allow pseudonyms
            var name = loadout != null && !string.IsNullOrEmpty(loadout.EntityName) ? loadout.EntityName : profile.Name;
            // Janky hack for borgs
            if (TryComp<NameIdentifierComponent>(entity.Value, out var identifier))
            {
                // Append our name identifier (why have a pseudonym for a role that has a complete name identifier group?)
                name = $"{name} {identifier.FullIdentifier}";
            }
            // End Frontier
            _humanoidSystem.LoadProfile(entity.Value, profile);
            _metaSystem.SetEntityName(entity.Value, name); // Frontier: profile.Name<name
            if (_configurationManager.GetCVar(CCVars.FlavorText))
            {
                var details = EnsureComp<DetailExaminableComponent>(entity.Value);
                details.Content = profile.FlavorText;
                details.OocNotes = profile.OocNotes;
                details.CustomSpeciesName = profile.CustomSpeciesName;
                details.HeadshotId = profile.HeadshotId;
                details.HeadshotImages = EntityManager.System<Content.Server._DeepLagoon.CharacterInfo.HeadshotSystem>().GetActive(profile.HeadshotId, session);
                details.CharacterCard = true;
                details.Erp = (byte)profile.ERPConsent;
                details.NonCon = (byte)profile.NonConConsent;
                details.Vore = (byte)profile.VoreConsent;
                Dirty(entity.Value, details);
            }
        }

        DoJobSpecials(job, entity.Value);
        if (prototype != null)
            SetPdaAndIdCardData(entity.Value, Name(entity.Value), prototype, station);
        _identity.QueueIdentityUpdate(entity.Value);
        return entity.Value;

        bool TryPlace(EntityUid mob)
        {
            if (place == null || place(mob))
                return true;

            Del(mob);
            return false;
        }
    }

    public void FinishDeferredInhandGear(EntityUid entity)
    {
        if (!TryComp<DeferredStartingHandGearComponent>(entity, out var pending))
            return;

        RemComp<DeferredStartingHandGearComponent>(entity);
        TryComp<DeferredStartingGearComponent>(entity, out var storage);
        FinishStartingGearHands(entity, pending.Items, pending.Assignments, storage?.Contents);
    }

    public void FinishDeferredStartingGear(EntityUid entity)
    {
        if (!TryComp<DeferredStartingGearComponent>(entity, out var pending))
            return;

        RemComp<DeferredStartingGearComponent>(entity);
        FinishStartingGear(entity, pending.Items, pending.Layout, pending.Contents, pending.Profile);
    }

    private void FinishStartingGear(EntityUid entity, List<StartingGearStorageItem> storageItems,
        IReadOnlyDictionary<string, BackpackItemPlacement>? layout, StartingContainerContents? contents, HumanoidCharacterProfile? profile)
    {
        FinishStartingGearStorage(entity, storageItems, layout, contents, profile: profile);

        var ev = new StartingGearEquippedEvent(entity);
        RaiseLocalEvent(entity, ref ev);
    }

    /// <summary>Filter only the validated spawn copy, before both cost planning and issue.</summary>
    internal static HashSet<ProtoId<LoadoutPrototype>> PrepareInstallations(RoleLoadout role, IPrototypeManager prototypes)
    {
        var installations = new HashSet<ProtoId<LoadoutPrototype>>();
        foreach (var (group, choices) in role.SelectedLoadouts)
        {
            if (group.Id is not ("ContractorCartridge" or "ContractorImplanter"))
                continue;

            choices.RemoveAll(choice =>
            {
                if (!prototypes.TryIndex(choice.Prototype, out var item) || item.StartingGear != null ||
                    item.Inhand.Count != 0 || item.Equipment.Count != 0 || item.Components.Count != 0 ||
                    item.Storage.Count != 1 || !item.Storage.TryGetValue("back", out var items) || items.Count != 1)
                    return false;

                if (role.BackpackLayout.Count > 0 && GetStartingGearStorageItems(item).Single().Key is { } key &&
                    role.BackpackLayout.GetValueOrDefault(key).Removed)
                    return true;

                return !installations.Add(choice.Prototype);
            });
        }
        return installations;
    }

    protected override bool TryUseStartingItem(EntityUid entity, EntityUid item)
    {
        if (TryComp<ImplanterComponent>(item, out var implanter))
        {
            // The empty implanter is still an item. On failure it keeps its original implant.
            if (implanter.Implant is { } implant &&
                !EntityManager.System<CrashRecoverySystem>().HasPendingImplantRecovery(entity, implant))
                EntityManager.System<ImplanterSystem>().TryImplantSelfOnSpawn(entity, item);
            return false;
        }

        return InventorySystem.TryGetSlotEntity(entity, "id", out var pda) && HasComp<PdaComponent>(pda) &&
            EntityManager.System<CartridgeLoaderSystem>().TryInstallStartingCartridge(pda.Value, item);
    }

    private void DoJobSpecials(ProtoId<JobPrototype>? job, EntityUid entity)
    {
        if (!_prototypeManager.TryIndex(job ?? string.Empty, out JobPrototype? prototype))
            return;

        foreach (var jobSpecial in prototype.Special)
        {
            jobSpecial.AfterEquip(entity);
        }
    }

    /// <summary>
    /// Sets the ID card and PDA name, job, and access data.
    /// </summary>
    /// <param name="entity">Entity to load out.</param>
    /// <param name="characterName">Character name to use for the ID.</param>
    /// <param name="jobPrototype">Job prototype to use for the PDA and ID.</param>
    /// <param name="station">The station this player is being spawned on.</param>
    public void SetPdaAndIdCardData(EntityUid entity, string characterName, JobPrototype jobPrototype, EntityUid? station)
    {
        // Identification is mandatory at spawn, including when the loadout's id slot
        // was explicitly removed, unaffordable, or omitted entirely.
        InventorySystem.TryGetSlotEntity(entity, "id", out var idUid);
        if (!TryComp<PdaComponent>(idUid, out var pdaComponent))
        {
            var previousId = idUid;
            if (previousId != null)
                InventorySystem.TryUnequip(entity, "id", silent: true, force: true);

            idUid = Spawn("ContractorPDA", Transform(entity).Coordinates);
            pdaComponent = Comp<PdaComponent>(idUid.Value);
            if (!InventorySystem.TryEquip(entity, idUid.Value, "id", silent: true, force: true))
                EntityManager.System<SharedHandsSystem>().TryPickupAnyHand(entity, idUid.Value, checkActionBlocker: false);

            if (previousId is { } previousCard && HasComp<IdCardComponent>(previousCard))
            {
                // Keep a directly equipped ID as the PDA's card, including its
                // non-access data, rather than leaving an extra unconfigured ID.
                var slots = EntityManager.System<ItemSlotsSystem>();
                if (slots.TryEject(idUid.Value, pdaComponent.IdSlot, null, out var generatedCard))
                    Del(generatedCard.Value);
                slots.TryInsert(idUid.Value, pdaComponent.IdSlot, previousCard, null);
            }
            else if (previousId != null)
                EntityManager.System<SharedHandsSystem>().TryPickupAnyHand(entity, previousId.Value, checkActionBlocker: false);
        }

        if (pdaComponent.ContainedId == null)
        {
            var newCard = Spawn(pdaComponent.IdCard ?? "ContractorIDCard", Transform(entity).Coordinates);
            EntityManager.System<ItemSlotsSystem>().TryInsert(idUid.Value, pdaComponent.IdSlot, newCard, null);
        }

        if (pdaComponent.ContainedId is not { } cardId || !TryComp<IdCardComponent>(cardId, out var card))
            return;

        _cardSystem.TryChangeFullName(cardId, characterName, card);
        _cardSystem.TryChangeJobTitle(cardId, jobPrototype.LocalizedName, card);

        if (_prototypeManager.TryIndex(jobPrototype.Icon, out var jobIcon))
            _cardSystem.TryChangeJobIcon(cardId, jobIcon, card);

        var extendedAccess = false;
        if (station != null)
        {
            extendedAccess = CompOrNull<StationJobsComponent>(station.Value)?.ExtendedAccess ?? false;
        }

        _accessSystem.SetAccessToJob(cardId, jobPrototype, extendedAccess);

        _pdaSystem.SetOwner(idUid.Value, pdaComponent, entity, characterName);
    }


    #endregion Player spawning helpers
}

/// <summary>
/// Ordered broadcast event fired on any spawner eligible to attempt to spawn a player.
/// This event's success is measured by if SpawnResult is not null.
/// You should not make this event's success rely on random chance.
/// This event is designed to use ordered handling. You probably want SpawnPointSystem to be the last handler.
/// </summary>
[PublicAPI]
public sealed class PlayerSpawningEvent : EntityEventArgs
{
    /// <summary>
    /// The entity spawned, if any. You should set this if you succeed at spawning the character, and leave it alone if it's not null.
    /// </summary>
    public EntityUid? SpawnResult;
    /// <summary>
    /// The job to use, if any.
    /// </summary>
    public readonly ProtoId<JobPrototype>? Job;
    /// <summary>
    /// The profile to use, if any.
    /// </summary>
    public readonly HumanoidCharacterProfile? HumanoidCharacterProfile;
    /// <summary>
    /// The target station, if any.
    /// </summary>
    public readonly EntityUid? Station;
    /// <summary>
    /// Delta-V: Desired SpawnPointType, if any.
    /// </summary>
    public readonly SpawnPointType DesiredSpawnPointType;
    /// <summary>
    /// Frontier: The session associated with the entity, if any.
    /// </summary>
    public readonly ICommonSession? Session;

    public readonly bool DeferStartingGear;

    public PlayerSpawningEvent(ProtoId<JobPrototype>? job, HumanoidCharacterProfile? humanoidCharacterProfile, EntityUid? station, SpawnPointType spawnPointType = SpawnPointType.Unset, ICommonSession? session = null, bool deferStartingGear = false) // Frontier: added session
    {
        Job = job;
        HumanoidCharacterProfile = humanoidCharacterProfile;
        Station = station;
        DesiredSpawnPointType = spawnPointType;
        Session = session; // Frontier
        DeferStartingGear = deferStartingGear;
    }
}
