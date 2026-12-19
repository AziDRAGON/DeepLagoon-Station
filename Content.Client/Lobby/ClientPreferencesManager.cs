using System.Linq;
using Content.Shared._Mono.Company;
using Content.Shared.Preferences;
using Content.Shared._DeepLagoon.Loadouts;
using Robust.Client;
using Robust.Client.Player;
using Robust.Shared.Network;
using Robust.Shared.Utility;
using Robust.Shared.Prototypes;

namespace Content.Client.Lobby
{
    /// <summary>
    ///     Receives <see cref="PlayerPreferences" /> and <see cref="GameSettings" /> from the server during the initial
    ///     connection.
    ///     Stores preferences on the server through <see cref="SelectCharacter" /> and <see cref="UpdateCharacter" />.
    /// </summary>
    public sealed partial class ClientPreferencesManager : IClientPreferencesManager
    {
        [Dependency] private IClientNetManager _netManager = default!;
        [Dependency] private IBaseClient _baseClient = default!;
        [Dependency] private IPlayerManager _playerManager = default!;

        [Dependency] private IEntityManager _entities = default!;
        private NetUserId? _accessUser;
        public event Action? PrivateLoadoutsChanged;
        public event Action? OnServerDataLoaded;
        public event Action<bool>? OnChatPanelSaved;
        private int _chatPanelRevision;

        public void UpdateChatPanelSettings(string data)
        {
            if (Preferences == null || Settings == null || data.Length > MsgChatPanelSettings.MaxLength)
                return;
            Preferences.ChatPanelSettings = data;
            _netManager.ClientSendMessage(new MsgChatPanelSettings { Data = data, Revision = ++_chatPanelRevision });
        }

        public GameSettings Settings { get; private set; } = default!;
        public PlayerPreferences Preferences { get; private set; } = default!;

        public void Initialize()
        {
            _netManager.RegisterNetMessage<MsgPrivateLoadouts>(HandlePrivateLoadouts);
            _netManager.RegisterNetMessage<MsgPreferencesAndSettings>(HandlePreferencesAndSettings);
            _netManager.RegisterNetMessage<MsgUpdateCharacter>();
            _netManager.RegisterNetMessage<MsgSelectCharacter>();
            _netManager.RegisterNetMessage<MsgDeleteCharacter>();
            _netManager.RegisterNetMessage<MsgChatPanelSettings>();
            _netManager.RegisterNetMessage<MsgChatPanelSettingsSaved>(msg =>
            {
                if (msg.Revision == _chatPanelRevision)
                    OnChatPanelSaved?.Invoke(msg.Success);
            });

            // Initialize is raised after the entity systems have already shut down.
            _baseClient.PlayerLeaveServer += (_, _) =>
            {
                if (_accessUser is { } user)
                    _entities.System<PersonalLoadoutSystem>().ForgetAccess(user);
            };
            _baseClient.RunLevelChanged += BaseClientOnRunLevelChanged;
        }

        private void HandlePrivateLoadouts(MsgPrivateLoadouts message)
        {
            if (_playerManager.LocalSession is not { } session)
                return;
            var system = _entities.System<PersonalLoadoutSystem>();
            _accessUser = session.UserId;
            system.SetAccess(session.UserId, message.Items);
            if (Preferences == null)
                return;
            foreach (var profile in Preferences.Characters.Values.OfType<HumanoidCharacterProfile>())
                system.RemoveInaccessible(profile, session);
            PrivateLoadoutsChanged?.Invoke();
        }

        private void BaseClientOnRunLevelChanged(object? sender, RunLevelChangedEventArgs e)
        {
            if (e.NewLevel == ClientRunLevel.Initialize)
            {
                _accessUser = null;
                Settings = default!;
                Preferences = default!;
            }
        }

        public void SelectCharacter(ICharacterProfile profile)
        {
            SelectCharacter(Preferences.IndexOfCharacter(profile));
        }

        public void SelectCharacter(int slot)
        {
            Preferences = new PlayerPreferences(Preferences.Characters, slot, Preferences.AdminOOCColor, Preferences.ChatPanelSettings);
            var msg = new MsgSelectCharacter
            {
                SelectedCharacterIndex = slot
            };
            _netManager.ClientSendMessage(msg);
        }

        public void UpdateCharacter(ICharacterProfile profile, int slot)
        {
            var collection = IoCManager.Instance!;

            // Verify company exists if this is a humanoid profile
            if (profile is HumanoidCharacterProfile humanoidProfile)
            {
                var protoManager = IoCManager.Resolve<IPrototypeManager>();
                if (!string.IsNullOrEmpty(humanoidProfile.Company) &&
                    humanoidProfile.Company != "None" &&
                    !protoManager.HasIndex<CompanyPrototype>(humanoidProfile.Company))
                {
                    profile = humanoidProfile.WithCompany("None");
                }
            }

            profile.EnsureValid(_playerManager.LocalSession!, collection);
            var characters = new Dictionary<int, ICharacterProfile>(Preferences.Characters) { [slot] = profile };
            Preferences = new PlayerPreferences(characters, Preferences.SelectedCharacterIndex, Preferences.AdminOOCColor, Preferences.ChatPanelSettings);
            var msg = new MsgUpdateCharacter
            {
                Profile = profile,
                Slot = slot
            };
            _netManager.ClientSendMessage(msg);
        }

        public void CreateCharacter(ICharacterProfile profile)
        {
            var characters = new Dictionary<int, ICharacterProfile>(Preferences.Characters);
            var lowest = Enumerable.Range(0, Settings.MaxCharacterSlots)
                .Except(characters.Keys)
                .FirstOrNull();

            if (lowest == null)
            {
                throw new InvalidOperationException("Out of character slots!");
            }

            var l = lowest.Value;
            characters.Add(l, profile);
            Preferences = new PlayerPreferences(characters, Preferences.SelectedCharacterIndex, Preferences.AdminOOCColor, Preferences.ChatPanelSettings);

            UpdateCharacter(profile, l);
        }

        public void DeleteCharacter(ICharacterProfile profile)
        {
            DeleteCharacter(Preferences.IndexOfCharacter(profile));
        }

        public void DeleteCharacter(int slot)
        {
            var characters = Preferences.Characters.Where(p => p.Key != slot);
            Preferences = new PlayerPreferences(characters, Preferences.SelectedCharacterIndex, Preferences.AdminOOCColor, Preferences.ChatPanelSettings);
            var msg = new MsgDeleteCharacter
            {
                Slot = slot
            };
            _netManager.ClientSendMessage(msg);
        }

        private void HandlePreferencesAndSettings(MsgPreferencesAndSettings message)
        {
            Preferences = message.Preferences;
            Settings = message.Settings;

            // Check if any character profiles have invalid companies and fix them
            if (Preferences != null)
            {
                var protoManager = IoCManager.Resolve<IPrototypeManager>();
                var needsUpdate = false;
                var characters = new Dictionary<int, ICharacterProfile>();

                foreach (var (slot, profile) in Preferences.Characters)
                {
                    var updatedProfile = profile;

                    if (profile is HumanoidCharacterProfile humanoidProfile &&
                        !string.IsNullOrEmpty(humanoidProfile.Company) &&
                        humanoidProfile.Company != "None" &&
                        !protoManager.HasIndex<CompanyPrototype>(humanoidProfile.Company))
                    {
                        updatedProfile = humanoidProfile.WithCompany("None");
                        needsUpdate = true;
                    }

                    characters[slot] = updatedProfile;
                }

                if (needsUpdate)
                {
                    Preferences = new PlayerPreferences(characters, Preferences.SelectedCharacterIndex, Preferences.AdminOOCColor, Preferences.ChatPanelSettings);

                    // Update the selected character on the server if needed
                    var selectedIndex = Preferences.SelectedCharacterIndex;
                    if (characters.TryGetValue(selectedIndex, out var selectedProfile))
                    {
                        var msg = new MsgUpdateCharacter
                        {
                            Profile = selectedProfile,
                            Slot = selectedIndex
                        };
                        _netManager.ClientSendMessage(msg);
                    }
                }
            }

            OnServerDataLoaded?.Invoke();
        }
    }
}
