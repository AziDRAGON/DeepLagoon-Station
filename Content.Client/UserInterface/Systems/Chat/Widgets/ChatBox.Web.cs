using Content.Client._DeepLagoon.WebUI;
using Content.Shared.Chat;
using Content.Client.Lobby;
using Content.Client.UserInterface.Systems.Chat.Controls;
using Robust.Client.UserInterface.Controls;
using System.Linq;
using Robust.Shared.Timing;

namespace Content.Client.UserInterface.Systems.Chat.Widgets;

public partial class ChatBox
{
    private GameWebView? _webChat;
    private bool _repopulatingWeb;
    private IClientPreferencesManager? _webPreferences;
    private float _emoteRefresh;
    private IReadOnlyList<(string Id, string Name)>? _emoteOptions;
    private string[] _emotePins = [];
    private string? _emotePayload;
    private readonly WebChatMessageCache _webPayloads = new();
    private string? _cachedWebSettingsSource;
    private ChatTabsSettings? _cachedWebSettings;
    public GameWebView? WebChat => _webChat;

    public void EnableTguiChat()
    {
        _webChatRequested = true;
        if (_useVanillaChat)
        {
            ChatInput.UseVanillaLayout();
            return;
        }
        MinSize = new System.Numerics.Vector2(0, 120);
        ChatInput.Visible = false;
        if (_webChat != null)
            return;
        _webChat = new GameWebView(chat: true, suspendWhenHidden: true)
        {
            Name = "TguiChat",
            MinHeight = 120
        };
        _webPreferences = IoCManager.Resolve<IClientPreferencesManager>();
        _webPreferences.OnServerDataLoaded += LoadWebProfile;
        _webChat.Message += (type, payload) =>
        {
            if (type == "act/compose") { Focus(); return; }
            if (type is "act/emote" or "act/emote-pin")
            {
                HandleEmoteShortcut(type, payload);
                return;
            }
            if (type != "panel/state_set" || _webPreferences.Preferences == null ||
                !TguiActionData.TryParse(payload, out _, TguiChunkAssembler.MaxSettingsLength))
                return;
            var settings = ChatTabsSettings.Deserialize(_webPreferences.Preferences.ChatPanelSettings) ?? new();
            if (settings.Tabs.Count == 0)
                settings.Tabs.Add(new ChatTabSettings { Name = Loc.GetString("chat-tabs-all"), Channels = (ChatChannel) uint.MaxValue });
            // Keep native tabs/settings alongside the original TGUI JSON.
            settings.WebState = payload;
            _webPreferences.UpdateChatPanelSettings(settings.Serialize());
        };
        LayoutContainer.SetAnchorPreset(_webChat, LayoutContainer.LayoutPreset.Wide);
        ChatBody.AddChild(_webChat);
        _webChat.Failed += () => SetChatMode(true, true);
        _webChat.Resumed += () =>
        {
            PublishEmoteShortcuts(force: true);
            PublishWebHistory(force: true);
        };
        Contents.Visible = false;
        // The controller owns history. Do not keep a second, hidden UI history.
        Contents.Clear();
        _webChat.Ready += () =>
        {
            RestoreWebSettings();
            PublishWebHistory(force: true);
        };
    }

    private void LoadWebProfile()
    {
        // Discard any transient layout used before the current account was loaded.
        _cachedWebSettings = null;
        RestoreWebSettings();
    }

    private void RestoreWebSettings()
    {
        _composer?.Fit();
        if (_webChat?.IsReady != true) return;
        var settings = CurrentWebSettings();
        if (!string.IsNullOrEmpty(settings.WebState))
            _webChat.Send("panel/state", "{\"state\":" + GameWebView.Quote(settings.WebState) + "}");
        PublishEmoteShortcuts(force: true);
    }

    private void UpdateWebEmotes(FrameEventArgs args)
    {
        if (_useVanillaChat || _webChat?.IsReady != true) return;
        _emoteRefresh -= args.DeltaSeconds;
        if (_emoteRefresh > 0) return;
        _emoteRefresh = 0.75f;
        PublishEmoteShortcuts();
    }

    private ChatTabsSettings CurrentWebSettings()
    {
        var source = _webPreferences?.Preferences?.ChatPanelSettings ?? "";
        if (_cachedWebSettings != null && source == _cachedWebSettingsSource) return _cachedWebSettings;
        _cachedWebSettingsSource = source;
        var settings = ChatTabsSettings.Deserialize(source) ?? new();
        if (settings.Tabs.Count == 0)
            settings.Tabs.Add(new ChatTabSettings { Name = Loc.GetString("chat-tabs-all"), Channels = (ChatChannel) uint.MaxValue });
        return _cachedWebSettings = settings;
    }

    private void HandleEmoteShortcut(string type, string payload)
    {
        if (!TguiActionData.TryParse(payload, out var args) || args!.String("id") is not { Length: > 0 and <= 64 } id) return;
        var emotes = _entManager.System<EmoteShortcutSystem>();
        if (type == "act/emote") { emotes.TryPlay(id); return; }
        if (_webPreferences?.ServerDataLoaded != true) return;
        var settings = CurrentWebSettings();
        if (!settings.PinnedEmotes.Remove(id))
        {
            if (settings.PinnedEmotes.Count >= 24 || !emotes.CanPlay(id)) return;
            settings.PinnedEmotes.Add(id);
        }
        _webPreferences.UpdateChatPanelSettings(settings.Serialize());
        PublishEmoteShortcuts();
    }

    private void PublishEmoteShortcuts(bool force = false)
    {
        if (_webChat?.IsReady != true) return;
        var available = _entManager.System<EmoteShortcutSystem>().DisplayOptions();
        var pinned = CurrentWebSettings().PinnedEmotes;
        if (!ReferenceEquals(_emoteOptions, available) || !_emotePins.SequenceEqual(pinned))
        {
            var json = "{\"available\":[" + string.Join(',', available.Select(emote =>
                "{\"id\":" + GameWebView.Quote(emote.Id) + ",\"name\":" + GameWebView.Quote(emote.Name) + "}")) +
                "],\"pinned\":[" + string.Join(',', pinned.Select(GameWebView.Quote)) + "]}";
            _emoteOptions = available;
            _emotePins = pinned.ToArray();
            force |= !string.Equals(_emotePayload, json, StringComparison.Ordinal);
            _emotePayload = json;
        }

        if (force && _emotePayload != null)
            _webChat.Send("deeplagoon/emotes", _emotePayload);
    }

    private void DisposeWebSettings()
    {
        if (_webPreferences != null)
            _webPreferences.OnServerDataLoaded -= LoadWebProfile;
    }

    private void PushWebMessage(ChatMessage message)
    {
        if (_useVanillaChat || _webChat?.IsReady != true || _repopulatingWeb || message.HideChat)
            return;
        _webChat.Send("chat/message", _webPayloads.GetPayload(message));
        _webPayloads.InvalidateHistory();
    }

    private void PublishWebHistory(bool force = false)
    {
        if (_useVanillaChat || _webChat?.IsReady != true) return;
        var messages = new List<ChatMessage>(Math.Min(2500, _controller.History.Count));
        for (var i = _controller.History.Count - 1; i >= 0 && messages.Count < 2500; i--)
            if (!_controller.History[i].Msg.HideChat) messages.Add(_controller.History[i].Msg);
        messages.Reverse();
        var payload = _webPayloads.HistoryUpdate(messages, force);
        if (payload == null) return;
        // Replace messages in the existing document. Reloading it flashes the
        // lobby panel, restarts CEF work and loses open menus/drafts.
        _webChat.Send("chat/replace", payload);
    }
}
