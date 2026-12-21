using Content.Client._NF.LateJoin;
using Content.Client.Audio;
using Content.Client.Eui;
using Content.Client.GameTicking.Managers;
using Content.Client.Lobby.UI;
using Content.Client.Message;
using Content.Client.UserInterface.Systems.Chat;
using Content.Client.Voting;
using Content.Shared.Audio;
using Robust.Shared.Prototypes;
using System.Linq;
using Content.Shared.CCVar;
using Content.Shared.Preferences;
using Robust.Client;
using Robust.Client.Console;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;
using PickerWindow = Content.Client._NF.LateJoin.Windows.PickerWindow;
using Content.Client._NF.CryoSleep;
using Robust.Client.UserInterface.CustomControls;
using static Content.Shared._NF.CryoSleep.SharedCryoSleepSystem;

namespace Content.Client.Lobby
{
    public sealed partial class LobbyState : Robust.Client.State.State
    {
        [Dependency] private IBaseClient _baseClient = default!;
        [Dependency] private IConfigurationManager _cfg = default!;
        [Dependency] private IClientConsoleHost _consoleHost = default!;
        [Dependency] private IEntityManager _entityManager = default!;
        [Dependency] private IResourceCache _resourceCache = default!;
        [Dependency] private IUserInterfaceManager _userInterfaceManager = default!;
        [Dependency] private IGameTiming _gameTiming = default!;
        [Dependency] private IVoteManager _voteManager = default!;
        [Dependency] private IPrototypeManager _prototypes = default!;
        [Dependency] private IClientPreferencesManager _preferences = default!;

        private ClientGameTicker _gameTicker = default!;
        private ContentAudioSystem _contentAudioSystem = default!;


        protected override Type? LinkedScreenType { get; } = typeof(LobbyGui);
        public LobbyGui? Lobby;

        // Frontier - save pickerwindow so it opens only once
        private PickerWindow? _pickerWindow = null;
        private CryoLobbySystem _cryoLobby = default!;
        private DefaultWindow? _cryoWindow;
        private Label? _cryoStatus;


        protected override void Startup()
        {

            if (_userInterfaceManager.ActiveScreen == null)
            {
                return;
            }

            Lobby = (LobbyGui) _userInterfaceManager.ActiveScreen;
            Lobby.Background.Start();

            var chatController = _userInterfaceManager.GetUIController<ChatUIController>();
            _gameTicker = _entityManager.System<ClientGameTicker>();
            _contentAudioSystem = _entityManager.System<ContentAudioSystem>();
            _contentAudioSystem.LobbySoundtrackChanged += UpdateLobbySoundtrackInfo;
            Lobby.MusicPlayer.Previous.OnPressed += OnPreviousTrack;
            Lobby.MusicPlayer.Next.OnPressed += OnNextTrack;
            Lobby.MusicPlayer.Pause.OnPressed += OnPauseMusic;
            _cryoLobby = _entityManager.System<CryoLobbySystem>();
            _cryoLobby.CharacterListReceived += OnCryoCharactersReceived;
            _cryoLobby.WakeupReceived += OnCryoWakeupResponse;

            chatController.SetMainChat(true);

            _voteManager.SetPopupContainer(Lobby.VoteContainer);
            LayoutContainer.SetAnchorPreset(Lobby, LayoutContainer.LayoutPreset.Wide);

            var lobbyNameCvar = _cfg.GetCVar(CCVars.ServerLobbyName);
            var serverName = _baseClient.GameInfo?.ServerName ?? string.Empty;

            Lobby.ServerName.Text = string.IsNullOrEmpty(lobbyNameCvar)
                ? Loc.GetString("ui-lobby-title", ("serverName", serverName))
                : lobbyNameCvar;

            var width = _cfg.GetCVar(CCVars.ServerLobbyRightPanelWidth);
            Lobby.MainContainer.SidePanelWidth = width;

            UpdateLobbyUi();

            Lobby.CharacterPreview.CharacterSetupButton.OnPressed += OnSetupPressed;
            Lobby.ReadyButton.OnPressed += OnReadyPressed;
            Lobby.ReadyButton.OnToggled += OnReadyToggled;

            _gameTicker.InfoBlobUpdated += UpdateLobbyUi;
            _gameTicker.LobbyStatusUpdated += LobbyStatusUpdated;
            _gameTicker.LobbyLateJoinStatusUpdated += LobbyLateJoinStatusUpdated;
        }

        private void OpenNewCharacterPicker()
        {
            _cryoWindow?.Close();

            _pickerWindow ??= new PickerWindow();
            _pickerWindow.OpenCentered();
        }

        private void OnCryoCharactersReceived(
            CryoCharacterListResponse response)
        {
            if (Lobby == null || _userInterfaceManager.GetUIController<LobbyUIController>().IsCharacterEditorOpen)
                return;

            if (response.Characters.Count == 0)
            {
                OpenNewCharacterPicker();
                return;
            }

            _cryoWindow?.Close();

            var window = new DefaultWindow
            {
                Title = Loc.GetString("cryo-picker-title"),
                MinWidth = 350
            };

            _cryoWindow = window;

            var content = new BoxContainer
            {
                Orientation = BoxContainer.LayoutOrientation.Vertical,
                SeparationOverride = 8
            };

            var scroll = new ScrollContainer { HScrollEnabled = false, ReturnMeasure = true, MaxHeight = 460 };
            scroll.AddChild(content);
            window.Contents.AddChild(scroll);

            content.AddChild(new Label
            {
                Text = Loc.GetString("cryo-returnable-characters")
            });

            foreach (var character in response.Characters)
            {
                var name = character.Slot is { } slot
                    ? Loc.GetString("cryo-picker-profile", ("slot", slot + 1), ("name", character.Name))
                    : character.Name;
                var button = new Button
                {
                    Text = Loc.GetString(character.IsSsd ? "cryo-picker-ssd" : "cryo-picker-wake", ("name", name))
                };

                button.OnPressed += _ =>
                {
                    _cryoLobby.Wakeup(character.Id);
                };

                if (character.Revived || character.IsSsd)
                {
                    content.AddChild(button);
                    continue;
                }

                var row = new BoxContainer
                {
                    Orientation = BoxContainer.LayoutOrientation.Horizontal,
                    SeparationOverride = 6
                };
                row.AddChild(button);

                var confirmed = false;
                var deepSleep = new Button
                {
                    Text = Loc.GetString("cryo-deep-sleep-button")
                };
                deepSleep.OnPressed += _ =>
                {
                    if (!confirmed)
                    {
                        confirmed = true;
                        deepSleep.Text = Loc.GetString("cryo-deep-sleep-confirm");
                        if (_cryoStatus != null)
                            _cryoStatus.Text = Loc.GetString("cryo-deep-sleep-warning");
                        return;
                    }

                    confirmed = false;
                    deepSleep.Text = Loc.GetString("cryo-deep-sleep-button");
                    _cryoLobby.DeepSleep(character.Id);
                };
                row.AddChild(deepSleep);
                content.AddChild(row);
            }

            if (_preferences.Preferences is { } prefs)
            {
                foreach (var slot in response.SpawnableSlots.OrderBy(index => index))
                {
                    if (!prefs.Characters.TryGetValue(slot, out var profile))
                        continue;

                    var join = new Button
                    {
                        Text = Loc.GetString("cryo-picker-join", ("slot", slot + 1), ("name", profile.Name))
                    };
                    join.OnPressed += _ =>
                    {
                        if (!window.IsOpen)
                            return;

                        if (_preferences.Preferences?.Characters.GetValueOrDefault(slot) != profile)
                        {
                            _cryoLobby.RequestCharacters();
                            return;
                        }

                        _preferences.SelectCharacter(slot);
                        _userInterfaceManager.GetUIController<LobbyUIController>().ReloadCharacterSetup();
                        OpenNewCharacterPicker();
                    };
                    content.AddChild(join);
                }

                bool CanCreate() => _preferences.Settings is { } settings &&
                    _preferences.Preferences is { } current && current.Characters.Count < settings.MaxCharacterSlots;

                var create = new Button
                {
                    Text = Loc.GetString("cryo-picker-create"),
                    Disabled = !CanCreate()
                };
                create.OnPressed += args =>
                {
                    if (!window.IsOpen || create.Disabled)
                        return;

                    if (!CanCreate())
                    {
                        _cryoLobby.RequestCharacters();
                        return;
                    }

                    create.Disabled = true;
                    var slot = _preferences.CreateCharacter(HumanoidCharacterProfile.Random());
                    _preferences.SelectCharacter(slot);
                    OnSetupPressed(args);
                };
                content.AddChild(create);
                if (create.Disabled)
                    content.AddChild(new Label { Text = Loc.GetString("cryo-picker-full") });

                var edit = new Button
                {
                    Text = Loc.GetString("cryo-picker-edit", ("slot", prefs.SelectedCharacterIndex + 1))
                };
                edit.OnPressed += OnSetupPressed;
                content.AddChild(edit);
            }

            _cryoStatus = new Label();
            content.AddChild(_cryoStatus);

            window.OpenCentered();
        }

        private void OnCryoWakeupResponse(
            WakeupRequestMessage.Response response)
        {
            if (_cryoWindow == null || _cryoStatus == null)
                return;

            if (response.Status == ReturnToBodyStatus.Success)
            {
                _cryoWindow.Close();
                return;
            }

            _cryoStatus.Text = response.Status switch
            {
                ReturnToBodyStatus.Occupied =>
                    "Криокапсула занята.",

                ReturnToBodyStatus.NoCryopodAvailable =>
                    "Нет доступных криокапсул.",

                ReturnToBodyStatus.Disabled =>
                    "Пробуждение отключено.",

                ReturnToBodyStatus.BodyMissing =>
                    Loc.GetString("cryo-return-body-unavailable"),

                ReturnToBodyStatus.DeepSleepDenied =>
                    Loc.GetString("cryo-deep-sleep-denied"),

                _ => "Не удалось пробудить персонажа."
            };
        }

        protected override void Shutdown()
        {
            // Close the background browser before switching to gameplay, including observing.
            Lobby?.Background.Stop();
            var chatController = _userInterfaceManager.GetUIController<ChatUIController>();
            chatController.SetMainChat(false);
            _gameTicker.InfoBlobUpdated -= UpdateLobbyUi;
            _gameTicker.LobbyStatusUpdated -= LobbyStatusUpdated;
            _gameTicker.LobbyLateJoinStatusUpdated -= LobbyLateJoinStatusUpdated;
            _contentAudioSystem.LobbySoundtrackChanged -= UpdateLobbySoundtrackInfo;
            Lobby!.MusicPlayer.Previous.OnPressed -= OnPreviousTrack;
            Lobby!.MusicPlayer.Next.OnPressed -= OnNextTrack;
            Lobby!.MusicPlayer.Pause.OnPressed -= OnPauseMusic;
            _cryoLobby.CharacterListReceived -= OnCryoCharactersReceived;
            _cryoLobby.WakeupReceived -= OnCryoWakeupResponse;

            _cryoWindow?.Close();
            _cryoWindow = null;
            _cryoStatus = null;

            _voteManager.ClearPopupContainer();

            Lobby!.CharacterPreview.CharacterSetupButton.OnPressed -= OnSetupPressed;
            Lobby!.ReadyButton.OnPressed -= OnReadyPressed;
            Lobby!.ReadyButton.OnToggled -= OnReadyToggled;

            Lobby = null;
        }

        public void SwitchState(LobbyGui.LobbyGuiState state)
        {
            // Yeah I hate this but LobbyState contains all the badness for now.
            Lobby?.SwitchState(state);
        }

        private void OnSetupPressed(BaseButton.ButtonEventArgs args)
        {
            _cryoWindow?.Close();
            SetReady(false);
            Lobby?.SwitchState(LobbyGui.LobbyGuiState.CharacterSetup);
        }

        private void OnReadyPressed(BaseButton.ButtonEventArgs args)
        {
            if (!_gameTicker.IsGameStarted)
                return;

            _cryoLobby.RequestCharacters();
        }



        private void OnReadyToggled(BaseButton.ButtonToggledEventArgs args)
        {
            SetReady(args.Pressed);
        }

        public override void FrameUpdate(FrameEventArgs e)
        {
            if (_gameTicker.IsGameStarted)
            {
                Lobby!.StartTime.Text = string.Empty;
                var roundTime = _gameTiming.CurTime.Subtract(_gameTicker.RoundStartTimeSpan);
                Lobby!.StationTime.Text = Loc.GetString("lobby-state-player-status-round-time", ("hours", roundTime.Hours), ("minutes", roundTime.Minutes));
                Lobby.RoundCountdown.Text = $"{(int) roundTime.TotalHours:00}:{roundTime.Minutes:00}";
                Lobby.RoundCountdownCaption.Text = Loc.GetString("dl-lobby-round-time-caption");
                return;
            }

            Lobby!.StationTime.Text = Loc.GetString("lobby-state-player-status-round-not-started");
            Lobby.RoundCountdown.Text = "--:--";
            Lobby.RoundCountdownCaption.Text = Loc.GetString("dl-lobby-countdown-caption");
            string text;

            if (_gameTicker.Paused)
            {
                text = Loc.GetString("lobby-state-paused");
                Lobby.RoundCountdownCaption.Text = Loc.GetString("dl-lobby-paused-caption");
            }
            else if (_gameTicker.StartTime < _gameTiming.CurTime)
            {
                Lobby!.StartTime.Text = Loc.GetString("lobby-state-soon");
                Lobby.RoundCountdownCaption.Text = Loc.GetString("dl-lobby-starting-caption");
                return;
            }
            else
            {
                var difference = _gameTicker.StartTime - _gameTiming.CurTime;
                var seconds = difference.TotalSeconds;
                if (seconds < 0)
                {
                    text = Loc.GetString(seconds < -5 ? "lobby-state-right-now-question" : "lobby-state-right-now-confirmation");
                }
                else if (difference.TotalHours >= 1)
                {
                    text = $"{Math.Floor(difference.TotalHours)}:{difference.Minutes:D2}:{difference.Seconds:D2}";
                }
                else
                {
                    text = $"{difference.Minutes:D2}:{difference.Seconds:D2}";
                }
                Lobby.RoundCountdown.Text = text;
            }

            Lobby!.StartTime.Text = Loc.GetString("lobby-state-round-start-countdown-text", ("timeLeft", text));
        }

        private void LobbyStatusUpdated()
        {
            UpdateLobbyBackground();
            UpdateLobbyUi();
        }

        private void LobbyLateJoinStatusUpdated()
        {
            Lobby!.ReadyButton.Disabled = _gameTicker.DisallowedLateJoin;
        }

        private void UpdateLobbyUi()
        {
            if (_gameTicker.IsGameStarted)
            {
                Lobby!.ReadyButton.Text = Loc.GetString("lobby-state-ready-button-join-state");
                Lobby!.ReadyButton.ToggleMode = false;
                Lobby!.ReadyButton.Disabled = _gameTicker.DisallowedLateJoin;
                Lobby!.ReadyButton.Pressed = false;
                Lobby!.ObserveButton.Disabled = false;
            }
            else
            {
                Lobby!.StartTime.Text = string.Empty;
                Lobby!.ReadyButton.ToggleMode = true;
                Lobby!.ReadyButton.Disabled = false;
                Lobby!.ReadyButton.Pressed = _gameTicker.AreWeReady;
                Lobby!.ReadyButton.Text = Loc.GetString(Lobby!.ReadyButton.Pressed ? "lobby-state-player-status-ready": "lobby-state-player-status-not-ready");
                Lobby!.ObserveButton.Disabled = true;
            }

            if (_gameTicker.ServerInfoBlob != null)
            {
                Lobby!.SetServerInfo(_gameTicker.ServerInfoBlob);
            }
        }

        private void UpdateLobbySoundtrackInfo(LobbySoundtrackChangedEvent ev)
        {
            if (ev.SoundtrackFilename == null)
            {
                Lobby!.MusicPlayer.SetTrack(null, null, null, _contentAudioSystem.CanSwitchLobbyTrack,
                    _contentAudioSystem.IsLobbyMusicPaused, _contentAudioSystem.CanPauseLobbyMusic);
            }
            else if (
                ev.SoundtrackFilename != null
                && _resourceCache.TryGetResource<AudioResource>(ev.SoundtrackFilename, out var lobbySongResource)
                )
            {
                var lobbyStream = lobbySongResource.AudioStream;
                var metadata = _prototypes.EnumeratePrototypes<LobbyMusicPrototype>()
                    .FirstOrDefault(track => track.Path.ToString() == ev.SoundtrackFilename);

                var trackTitle = metadata?.Name ?? lobbyStream.Title;
                var trackArtist = metadata?.Artist ?? lobbyStream.Artist;
                var title = string.IsNullOrEmpty(trackTitle)
                    ? Loc.GetString("lobby-state-song-unknown-title")
                    : trackTitle;

                var artist = string.IsNullOrEmpty(trackArtist)
                    ? Loc.GetString("lobby-state-song-unknown-artist")
                    : trackArtist;

                Lobby!.MusicPlayer.SetTrack(title, artist, metadata?.Cover, _contentAudioSystem.CanSwitchLobbyTrack,
                    _contentAudioSystem.IsLobbyMusicPaused, _contentAudioSystem.CanPauseLobbyMusic);
            }
        }

        private void OnPreviousTrack(BaseButton.ButtonEventArgs args) => _contentAudioSystem.SwitchLobbyTrack(-1);
        private void OnNextTrack(BaseButton.ButtonEventArgs args) => _contentAudioSystem.SwitchLobbyTrack(1);
        private void OnPauseMusic(BaseButton.ButtonEventArgs args) => _contentAudioSystem.ToggleLobbyMusicPaused();

        private void UpdateLobbyBackground()
        {
            Lobby!.Background.SetSource(_gameTicker.LobbyBackground);
        }

        private void SetReady(bool newReady)
        {
            if (_gameTicker.IsGameStarted)
            {
                return;
            }

            _consoleHost.ExecuteCommand($"toggleready {newReady}");
        }
    }
}
