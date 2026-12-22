using Content.Client.GameTicking.Managers;
using Content.Client.UserInterface.Systems.Actions.Controls;
using Content.Shared._DeepLagoon.Modsuits;
using Robust.Shared.Configuration;

namespace Content.Client.UserInterface.Systems.Actions;

[CVarDefs]
public sealed class RoundHotbarCVars
{
    public static readonly CVarDef<string> Scope =
        CVarDef.Create("deeplagoon.action_scope", "", CVar.CLIENTONLY | CVar.ARCHIVE);

    public static readonly CVarDef<string> Slots =
        CVarDef.Create("deeplagoon.action_slots", "", CVar.CLIENTONLY | CVar.ARCHIVE);
}

public sealed partial class ActionUIController
{
    [Dependency] private IConfigurationManager _layoutConfig = default!;

    private string[] _savedSlots = Array.Empty<string>();
    private bool _waitingForModProvider;

    private string? LayoutScope()
    {
        if (_playerManager.LocalEntity is not {} player)
            return null;

        var round = _entMan.System<ClientGameTicker>().ActionLayoutRound;
        return $"{round:N}/{_entMan.GetNetEntity(player)}";
    }

    private void LoadRoundSlots()
    {
        _waitingForModProvider = false;
        _savedSlots = Array.Empty<string>();
        if (LayoutScope() != _layoutConfig.GetCVar(RoundHotbarCVars.Scope))
            return;

        var saved = _layoutConfig.GetCVar(RoundHotbarCVars.Slots);
        if (saved.Length is > 0 and <= 32768)
            _savedSlots = saved.Split(',', 512);
    }

    private string? SlotKey(EntityUid id)
    {
        if (!_entMan.TryGetComponent<MetaDataComponent>(id, out var meta))
            return null;

        // Distinguish two identical tools on the same body. These IDs are only compared
        // against the player's current actions, never resolved as grants or commands.
        if (!_entMan.HasComponent<ModActionButtonComponent>(id))
            return $"@{meta.NetEntity}";

        // A replacement MOD or a re-pinned module creates new action entities.
        if (_actionsSystem == null || !_actionsSystem.TryGetActionData(id, out var action, logError: false))
            return null;
        if (action.BaseEvent is not ModPinnedModuleEvent)
            return meta.EntityPrototype?.ID;

        return _entMan.TryGetComponent<MetaDataComponent>(action.Container, out var provider)
            ? provider.EntityPrototype?.ID
            : null;
    }

    private bool RestoreRoundSlot(EntityUid action)
    {
        if (_savedSlots.Length == 0)
            return false;
        if (SlotKey(action) is not {} key)
        {
            // The action list can arrive before a pinned module's provider on the client.
            if (_entMan.HasComponent<ModActionButtonComponent>(action))
                _waitingForModProvider = true;
            return false;
        }

        var slot = Array.IndexOf(_savedSlots, key);
        if (slot < 0 || slot < _actions.Count && _actions[slot] != null)
            return false;

        while (_actions.Count <= slot)
            _actions.Add(null);
        _actions[slot] = action;
        return true;
    }

    private void RestorePendingModSlots()
    {
        if (!_waitingForModProvider)
            return;

        _waitingForModProvider = false;
        var count = _actions.Count;
        for (var i = 0; i < count; i++)
        {
            if (_actions[i] is {} action && RestoreRoundSlot(action))
                _actions[i] = null;
        }
        TrimBar();
    }

    private void AddBarAction(EntityUid id)
    {
        if (_savedSlots.Length > 0)
        {
            if (RestoreRoundSlot(id))
                return;

            for (var i = 0; i < _savedSlots.Length; i++)
            {
                // Only a deliberate drop can replace an absent action's saved position.
                if (i < _actions.Count && _actions[i] != null || _savedSlots[i].Length > 0)
                    continue;

                while (_actions.Count <= i)
                    _actions.Add(null);
                _actions[i] = id;
                return;
            }
            while (_actions.Count < _savedSlots.Length)
                _actions.Add(null);
        }

        _actions.Add(id);
    }

    private void RemoveBarSlot(int index)
    {
        if (_savedSlots.Length == 0)
        {
            _actions.RemoveAt(index);
            return;
        }

        _actions[index] = null;
        TrimBar();
    }

    private void TrimBar()
    {
        while (_actions.Count > 0 && _actions[^1] == null)
            _actions.RemoveAt(_actions.Count - 1);
    }

    private bool TryMoveBarAction(EntityUid action, ActionButton target)
    {
        if (_container == null || !_container.TryGetButtonIndex(target, out var to))
            return false;
        if (target.Locked || to < 0 || to > _actions.Count)
            return true;

        var from = _actions.IndexOf(action);
        var displaced = target.ActionId;
        if (to == _actions.Count)
            _actions.Add(action);
        else
            _actions[to] = action;
        if (from >= 0 && from != to)
            _actions[from] = displaced;
        else if (from < 0 && displaced != null)
            _actions.Add(displaced);
        TrimBar();

        if (LayoutScope() is not {} scope)
            return true;

        // Snapshot the whole bar on a deliberate drop, including slots beyond the digit keys.
        // Save immediately because a crash skips the normal client shutdown.
        _savedSlots = new string[_actions.Count];
        for (var i = 0; i < _actions.Count; i++)
            _savedSlots[i] = _actions[i] is {} id ? SlotKey(id) ?? "" : "";

        var saved = string.Join(",", _savedSlots);
        if (scope != _layoutConfig.GetCVar(RoundHotbarCVars.Scope) ||
            saved != _layoutConfig.GetCVar(RoundHotbarCVars.Slots))
        {
            _layoutConfig.SetCVar(RoundHotbarCVars.Scope, scope);
            _layoutConfig.SetCVar(RoundHotbarCVars.Slots, saved);
            _layoutConfig.SaveToFile();
        }
        return true;
    }
}
