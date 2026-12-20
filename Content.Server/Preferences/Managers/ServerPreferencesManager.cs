using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Server.Administration.Logs;
using Content.Shared._DeepLagoon.InteractionPanel;
using Content.Shared.Database;
using Content.Shared.CCVar;
using Content.Shared.Preferences;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Server.Preferences.Managers
{
    /// <summary>
    /// Sends <see cref="MsgPreferencesAndSettings"/> before the client joins the lobby.
    /// Receives <see cref="MsgSelectCharacter"/> and <see cref="MsgUpdateCharacter"/> at any time.
    /// </summary>
    public sealed partial class ServerPreferencesManager : IServerPreferencesManager, IPostInjectInit
    {
        [Dependency] private IServerNetManager _netManager = default!;
        [Dependency] private IConfigurationManager _cfg = default!;
        [Dependency] private IServerDbManager _db = default!;
        [Dependency] private IPlayerManager _playerManager = default!;
        [Dependency] private IDependencyCollection _dependencies = default!;
        [Dependency] private IPrototypeManager _protos = default!;
        [Dependency] private ILogManager _log = default!;
        [Dependency] private UserDbDataManager _userDb = default!;
        [Dependency] private IEntityManager _entityManager = default!;
        [Dependency] private IAdminLogManager _adminLog = default!;

        // Cache player prefs on the server so we don't need as much async hell related to them.
        private readonly Dictionary<NetUserId, PlayerPrefData> _cachedPlayerPrefs =
            new();

        private ISawmill _sawmill = default!;

        private int MaxCharacterSlots => _cfg.GetCVar(CCVars.GameMaxCharacterSlots);

        private int CharacterSlotLimit(NetUserId userId)
            => _cachedPlayerPrefs.TryGetValue(userId, out var data) && data.Prefs != null
                ? Math.Max(MaxCharacterSlots, data.Prefs.Characters.Keys.DefaultIfEmpty(-1).Max() + 1)
                : MaxCharacterSlots;

        public void Init()
        {
            _netManager.RegisterNetMessage<MsgPreferencesAndSettings>();
            _netManager.RegisterNetMessage<MsgPrivateLoadouts>();
            _netManager.RegisterNetMessage<MsgSelectCharacter>(HandleSelectCharacterMessage);
            _netManager.RegisterNetMessage<MsgUpdateCharacter>(HandleUpdateCharacterMessage);
            _netManager.RegisterNetMessage<MsgDeleteCharacter>(HandleDeleteCharacterMessage);
            _netManager.RegisterNetMessage<MsgChatPanelSettings>(HandleChatPanelSettings);
            _netManager.RegisterNetMessage<MsgChatPanelSettingsSaved>();
            _sawmill = _log.GetSawmill("prefs");
        }

        private async void HandleSelectCharacterMessage(MsgSelectCharacter message)
        {
            var index = message.SelectedCharacterIndex;
            var userId = message.MsgChannel.UserId;

            if (!_cachedPlayerPrefs.TryGetValue(userId, out var prefsData) || !prefsData.PrefsLoaded)
            {
                _sawmill.Warning("prefs", $"User {userId} tried to modify preferences before they loaded.");
                return;
            }

            if (index < 0 || index >= CharacterSlotLimit(userId))
            {
                return;
            }

            var curPrefs = prefsData.Prefs!;

            if (!curPrefs.Characters.ContainsKey(index))
            {
                // Non-existent slot.
                return;
            }

            prefsData.Prefs = new PlayerPreferences(curPrefs.Characters, index, curPrefs.AdminOOCColor, curPrefs.ChatPanelSettings);

            if (ShouldStorePrefs(message.MsgChannel.AuthType))
            {
                await _db.SaveSelectedCharacterIndexAsync(message.MsgChannel.UserId, message.SelectedCharacterIndex);
            }
        }

        private async void HandleUpdateCharacterMessage(MsgUpdateCharacter message)
        {
            var userId = message.MsgChannel.UserId;

            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (message.Profile == null)
                _sawmill.Error($"User {userId} sent a {nameof(MsgUpdateCharacter)} with a null profile in slot {message.Slot}.");
            else
                await SetProfile(userId, message.Slot, message.Profile, false);
        }

        public async Task SetProfile(NetUserId userId, int slot, ICharacterProfile profile,
            bool authoritative = true, bool persist = true) // Mono
        {
            if (!_cachedPlayerPrefs.TryGetValue(userId, out var prefsData) || !prefsData.PrefsLoaded)
            {
                _sawmill.Error($"Tried to modify user {userId} preferences before they loaded.");
                return;
            }

            if (slot < 0 || slot >= CharacterSlotLimit(userId))
                return;

            var curPrefs = prefsData.Prefs!;
            var session = _playerManager.GetSessionById(userId);

            profile.EnsureValid(session, _dependencies);
            // Mono
            if (!authoritative && profile is HumanoidCharacterProfile humanoid)
            {
                if (!_entityManager.System<Content.Shared._DeepLagoon.DiscordLink.SharedDiscordBoostSystem>().CanCustomizeSpeechBubble(session))
                {
                    var bubble = curPrefs.Characters.TryGetValue(slot, out var saved) && saved is HumanoidCharacterProfile old
                        ? old.SpeechBarks.BubbleStyle : Content.Shared._DeepLagoon.Speech.SpeechBubbleStyle.Default;
                    humanoid = humanoid.WithSpeechBarks(humanoid.SpeechBarks with { BubbleStyle = bubble });
                }
                if (_entityManager.System<Content.Server._DeepLagoon.Tattoos.TattooArtworkSystem>().IsBanned(userId))
                {
                    var appearance = humanoid.Appearance.Clone();
                    appearance.Tattoos = curPrefs.Characters.TryGetValue(slot, out var stored) && stored is HumanoidCharacterProfile previous
                        ? Content.Shared._DeepLagoon.Tattoos.Tattoo.Sanitize(previous.Appearance.Tattoos) : [];
                    humanoid = humanoid.WithCharacterAppearance(appearance);
                }
                var previousTattoos = curPrefs.Characters.Values.OfType<HumanoidCharacterProfile>().SelectMany(p => p.Appearance.Tattoos);
                if (humanoid.Appearance.Tattoos.Any(t => !_entityManager.System<Content.Server._DeepLagoon.Tattoos.TattooArtworkSystem>().Accept(userId, t, previousTattoos)))
                    return;
                if (curPrefs.Characters.TryGetValue(slot, out var oldProfile) && oldProfile is HumanoidCharacterProfile oldHumanoid)
                    profile = humanoid
                        .WithHeadshotId(oldHumanoid.HeadshotId)
                        .WithBankBalance(oldHumanoid.BankBalance)
                        .WithPersistentData(oldHumanoid.Flags, oldHumanoid.Components, oldHumanoid.Items); // Mono
                else
                    profile = humanoid
                        .WithHeadshotId(string.Empty)
                        .WithBankBalance(HumanoidCharacterProfile.DefaultBalance)
                        .WithPersistentData([], [], []); // Mono
            }

            var profiles = new Dictionary<int, ICharacterProfile>(curPrefs.Characters)

            {
                [slot] = profile
            };

            prefsData.Prefs = new PlayerPreferences(profiles, curPrefs.SelectedCharacterIndex, curPrefs.AdminOOCColor, curPrefs.ChatPanelSettings);

            // In-round panel changes are logged where they take effect on the live body.
            // Only compare existing profiles: creating a character is not a consent change.
            if (!authoritative && profile is HumanoidCharacterProfile updated
                && curPrefs.Characters.TryGetValue(slot, out var previousProfile)
                && previousProfile is HumanoidCharacterProfile previousConsentProfile)
            {
                foreach (var category in new[] { InteractionPanelCategory.Erotic, InteractionPanelCategory.NonCon, InteractionPanelCategory.Vore })
                {
                    var before = previousConsentProfile.GetInteractionPanelConsent(category);
                    var after = updated.GetInteractionPanelConsent(category);
                    if (before == after)
                        continue;

                    _adminLog.Add(LogType.Chat, LogImpact.Low,
                        $"InteractionPanelConsent changed by {session:Player} ({userId}, {session.Name}) for character {updated.Name} (slot {slot}): category={category}; before={before}; after={after}; source=character editor");
                }
            }

            // Bank transactions already saved the character balance atomically.
            if (persist && ShouldStorePrefs(session.Channel.AuthType))
                await _db.SaveCharacterSlotAsync(userId, profile, slot);
        }

        public bool TryUpdateCachedBankBalance(NetUserId userId, int slot, HumanoidCharacterProfile expectedProfile, long balance)
        {
            if (balance < 0 || slot < 0 ||
                !_cachedPlayerPrefs.TryGetValue(userId, out var data) || !data.PrefsLoaded || data.Prefs is not { } prefs ||
                !prefs.Characters.TryGetValue(slot, out var current) || !ReferenceEquals(current, expectedProfile))
                return false;

            // This profile already passed load/edit validation. Revalidating all appearance/loadout data on every
            // financial transaction is unnecessary, and may mutate the role loadouts shared by a profile clone.
            // Never accept a client-supplied profile or overwrite a slot replaced while the database was busy.
            var profiles = new Dictionary<int, ICharacterProfile>(prefs.Characters)
            {
                [slot] = expectedProfile.WithBankBalance(balance)
            };
            data.Prefs = new PlayerPreferences(profiles, prefs.SelectedCharacterIndex, prefs.AdminOOCColor, prefs.ChatPanelSettings);
            return true;
        }

        private async void HandleDeleteCharacterMessage(MsgDeleteCharacter message)
        {
            var slot = message.Slot;
            var userId = message.MsgChannel.UserId;

            if (!_cachedPlayerPrefs.TryGetValue(userId, out var prefsData) || !prefsData.PrefsLoaded)
            {
                _sawmill.Warning("prefs", $"User {userId} tried to modify preferences before they loaded.");
                return;
            }

            if (slot < 0 || slot >= CharacterSlotLimit(userId))
            {
                return;
            }

            var curPrefs = prefsData.Prefs!;

            // If they try to delete the slot they have selected then we switch to another one.
            // Of course, that's only if they HAVE another slot.
            int? nextSlot = null;
            if (curPrefs.SelectedCharacterIndex == slot)
            {
                // That ! on the end is because Rider doesn't like .NET 5.
                var (ns, profile) = curPrefs.Characters.FirstOrDefault(p => p.Key != message.Slot)!;
                if (profile == null)
                {
                    // Only slot left, can't delete.
                    return;
                }

                nextSlot = ns;
            }

            var arr = new Dictionary<int, ICharacterProfile>(curPrefs.Characters);
            if (curPrefs.Characters.TryGetValue(slot, out var removed) && removed is HumanoidCharacterProfile removedHumanoid)
                IoCManager.Resolve<Robust.Shared.GameObjects.IEntityManager>().System<Content.Server._DeepLagoon.CharacterInfo.HeadshotSystem>().Delete(removedHumanoid.HeadshotId);
            if (!arr.Remove(slot))
                return;

            _entityManager.System<Content.Server._NF.CryoSleep.CryoSleepSystem>()
                .ForgetCharacterSlot(userId, slot);

            prefsData.Prefs = new PlayerPreferences(arr, nextSlot ?? curPrefs.SelectedCharacterIndex, curPrefs.AdminOOCColor, curPrefs.ChatPanelSettings);

            if (ShouldStorePrefs(message.MsgChannel.AuthType))
            {
                if (nextSlot != null)
                {
                    await _db.DeleteSlotAndSetSelectedIndex(userId, slot, nextSlot.Value);
                }
                else
                {
                    await _db.SaveCharacterSlotAsync(userId, null, slot);
                }
            }
        }

        // Should only be called via UserDbDataManager.
        public async Task LoadData(ICommonSession session, CancellationToken cancel)
        {
            if (!ShouldStorePrefs(session.Channel.AuthType))
            {
                // Don't store data for guests.
                var prefsData = new PlayerPrefData
                {
                    PrefsLoaded = true,
                    Prefs = new PlayerPreferences(
                        new[] { new KeyValuePair<int, ICharacterProfile>(0, HumanoidCharacterProfile.Random()) },
                        0, Color.Transparent)
                };

                _cachedPlayerPrefs[session.UserId] = prefsData;
            }
            else
            {
                var prefsData = new PlayerPrefData();
                _cachedPlayerPrefs[session.UserId] = prefsData;
                await LoadPrefs();

                async Task LoadPrefs()
                {
                    var prefs = await GetOrCreatePreferencesAsync(session.UserId, cancel);
                    // A Control mutation may finish while the database is loading this account.
                    string[] items;
                    int version;
                    do
                    {
                        version = prefsData.AccessVersion;
                        items = await _db.GetPrivateLoadouts(session.UserId, cancel);
                    } while (version != prefsData.AccessVersion);
                    cancel.ThrowIfCancellationRequested();
                    if (_cachedPlayerPrefs.GetValueOrDefault(session.UserId) != prefsData)
                        return;
                    _entityManager.System<PersonalLoadoutSystem>().SetAccess(session.UserId, items);
                    prefsData.Prefs = prefs;
                }
            }
        }

        public void FinishLoad(ICommonSession session)
        {
            // This is a separate step from the actual database load.
            // Sanitizing preferences requires play time info due to loadouts.
            // And play time info is loaded concurrently from the DB with preferences.
            var prefsData = _cachedPlayerPrefs[session.UserId];
            DebugTools.Assert(prefsData.Prefs != null);
            prefsData.Prefs = SanitizePreferences(session, prefsData.Prefs, _dependencies);

            prefsData.PrefsLoaded = true;

            SendPrivateAccess(session);
            SendPreferences(session);

            // Frontier: notify other entities that your player data is loaded.
            if (session.AttachedEntity != null)
                _entityManager.EventBus.RaiseLocalEvent(session.AttachedEntity.Value, new PreferencesLoadedEvent(session, prefsData.Prefs));
        }

        private void SendPrivateAccess(ICommonSession session)
        {
            var items = _entityManager.System<PersonalLoadoutSystem>().PrivateItems(session.UserId);
            _netManager.ServerSendMessage(new MsgPrivateLoadouts { Items = items }, session.Channel);
        }

        public void ChangePrivateAccess(NetUserId user, string item, bool grant)
        {
            if (!_cachedPlayerPrefs.TryGetValue(user, out var data))
                return;
            data.AccessVersion++;
            if (!_playerManager.TryGetSessionById(user, out var session))
                return;
            var system = _entityManager.System<PersonalLoadoutSystem>();
            var items = system.PrivateItems(user).ToHashSet();
            if (grant)
                items.Add(item);
            else
                items.Remove(item);
            system.SetAccess(user, items);
            if (!grant && data.Prefs != null)
            {
                foreach (var profile in data.Prefs.Characters.Values.OfType<HumanoidCharacterProfile>())
                    system.RemoveInaccessible(profile, session);
            }
            if (data.PrefsLoaded)
                SendPrivateAccess(session);
        }

        public void SendPreferences(ICommonSession session)
        {
            if (!TryGetCachedPreferences(session.UserId, out var preferences))
                return;
            var message = new MsgPreferencesAndSettings
            {
                Preferences = preferences,
                Settings = new GameSettings { MaxCharacterSlots = CharacterSlotLimit(session.UserId) }
            };
            _netManager.ServerSendMessage(message, session.Channel);
        }

        public void OnClientDisconnected(ICommonSession session)
        {
            _cachedPlayerPrefs.Remove(session.UserId);
            _entityManager.System<PersonalLoadoutSystem>().ForgetAccess(session.UserId);
        }

        public bool HavePreferencesLoaded(ICommonSession session)
        {
            return _cachedPlayerPrefs.ContainsKey(session.UserId);
        }


        /// <summary>
        /// Tries to get the preferences from the cache
        /// </summary>
        /// <param name="userId">User Id to get preferences for</param>
        /// <param name="playerPreferences">The user preferences if true, otherwise null</param>
        /// <returns>If preferences are not null</returns>
        public bool TryGetCachedPreferences(NetUserId userId,
            [NotNullWhen(true)] out PlayerPreferences? playerPreferences)
        {
            if (_cachedPlayerPrefs.TryGetValue(userId, out var prefs))
            {
                playerPreferences = prefs.Prefs;
                return prefs.Prefs != null;
            }

            playerPreferences = null;
            return false;
        }

        /// <summary>
        /// Retrieves preferences for the given username from storage.
        /// </summary>
        public PlayerPreferences GetPreferences(NetUserId userId)
        {
            var prefs = _cachedPlayerPrefs[userId].Prefs;
            if (prefs == null)
            {
                throw new InvalidOperationException("Preferences for this player have not loaded yet.");
            }

            return prefs;
        }

        /// <summary>
        /// Retrieves preferences for the given username from storage or returns null.
        /// </summary>
        public PlayerPreferences? GetPreferencesOrNull(NetUserId? userId)
        {
            if (userId == null)
                return null;

            if (_cachedPlayerPrefs.TryGetValue(userId.Value, out var pref))
                return pref.Prefs;
            return null;
        }

        private async Task<PlayerPreferences> GetOrCreatePreferencesAsync(NetUserId userId, CancellationToken cancel)
        {
            var prefs = await _db.GetPlayerPreferencesAsync(userId, cancel);
            if (prefs is null)
            {
                return await _db.InitPrefsAsync(userId, HumanoidCharacterProfile.Random(), cancel);
            }

            return prefs;
        }

        public async Task RefreshPreferencesAsync(ICommonSession session, CancellationToken cancel)
        {
            if (!_cachedPlayerPrefs.TryGetValue(session.UserId, out var prefsData))
                return;

            var loadTask = LoadPrefs();
            _cachedPlayerPrefs[session.UserId] = prefsData;

            await loadTask;
            return;

            async Task LoadPrefs()
            {
                var prefs = await _db.GetPlayerPreferencesAsync(session.UserId, cancel);

                if (prefs != null)
                {
                    foreach (var profile in prefs.Characters.Values.OfType<HumanoidCharacterProfile>())
                        _entityManager.System<PersonalLoadoutSystem>().RemoveInaccessible(profile, session);
                    prefsData.Prefs = prefs;
                    prefsData.PrefsLoaded = true;

                    var msg = new MsgPreferencesAndSettings
                    {
                        Preferences = prefs,
                        Settings = new GameSettings
                        {
                            MaxCharacterSlots = CharacterSlotLimit(session.UserId)
                        }
                    };

                    _netManager.ServerSendMessage(msg, session.Channel);
                }
            }
        }


        private PlayerPreferences SanitizePreferences(ICommonSession session, PlayerPreferences prefs, IDependencyCollection collection)
        {
            // Clean up preferences in case of changes to the game,
            // such as removed jobs still being selected.

            return new PlayerPreferences(prefs.Characters.Select(p =>
            {
                return new KeyValuePair<int, ICharacterProfile>(p.Key, p.Value.Validated(session, collection));
            }), prefs.SelectedCharacterIndex, prefs.AdminOOCColor, prefs.ChatPanelSettings);
        }

        public IEnumerable<KeyValuePair<NetUserId, ICharacterProfile>> GetSelectedProfilesForPlayers(
            List<NetUserId> usernames)
        {
            return usernames
                .Select(p => (_cachedPlayerPrefs[p].Prefs, p))
                .Where(p => p.Prefs != null)
                .Select(p => new KeyValuePair<NetUserId, ICharacterProfile>(p.p, p.Prefs!.SelectedCharacter));
        }

        internal static bool ShouldStorePrefs(LoginType loginType)
        {
            return loginType.HasStaticUserId();
        }

        private sealed class PlayerPrefData
        {
            public int AccessVersion;
            public bool PrefsLoaded;
            public PlayerPreferences? Prefs;
        }

        void IPostInjectInit.PostInject()
        {
            _userDb.AddOnLoadPlayer(LoadData);
            _userDb.AddOnFinishLoad(FinishLoad);
            _userDb.AddOnPlayerDisconnect(OnClientDisconnected);
        }
    }

    // Frontier: event for notifying that preferences for a particular player have loaded in.
    public sealed class PreferencesLoadedEvent : EntityEventArgs
    {
        public readonly ICommonSession Session;
        public readonly PlayerPreferences Prefs;

        public PreferencesLoadedEvent(ICommonSession session, PlayerPreferences prefs)
        {
            Session = session;
            Prefs = prefs;
        }
    }
    // End Frontier
}
