using System.Linq;
using Content.Server.EUI;
using Content.Shared.ActionBlocker;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Verbs;
using Robust.Shared.Player;
using Robust.Shared.Random;

namespace Content.Server._DeepLagoon.CryptoFarm;

public sealed partial class CryptoFarmSystem
{
    [Dependency] private ActionBlockerSystem _repairActionBlocker = default!;
    [Dependency] private IRobustRandom _repairRandom = default!;
    [Dependency] private EuiManager _repairEuiManager = default!;
    private readonly Dictionary<EntityUid, CryptoFarmRepairEui> _repairSessions = new();
    private TimeSpan _nextRepairValidation;

    private void InitializeBreakdowns()
    {
        SubscribeLocalEvent<CryptoFarmComponent, GetVerbsEvent<AlternativeVerb>>(OnRepairVerb);
        SubscribeLocalEvent<CryptoFarmComponent, InteractHandEvent>(OnRepairHand);
    }

    // Stored as active work, not wall-clock time: parking, refuelling and power cuts cannot reset progress.
    public static bool AdvanceBreakdown(CryptoFarmComponent farm, double lubricantSeconds,
        double coolantSeconds, Func<float, bool> roll, CryptoFarmSettings? settings = null)
    {
        if (farm.Broken) return true;
        var balance = settings ?? CryptoFarmSettings.Default;
        if (!balance.BreakdownsEnabled) return false;
        farm.LubricantWorkSeconds += Math.Max(0, lubricantSeconds);
        farm.CoolantWorkSeconds += Math.Max(0, coolantSeconds);
        // A shorter live interval can make an old timer overdue. Roll once on the next
        // active tick for that liquid, rather than generating a burst of historical rolls.
        if (lubricantSeconds > 0 && farm.LubricantWorkSeconds >= balance.LubricantIntervalSeconds - 0.00001)
        {
            farm.LubricantWorkSeconds = Math.Max(0, farm.LubricantWorkSeconds - balance.LubricantIntervalSeconds)
                % balance.LubricantIntervalSeconds;
            if (balance.LubricantChance > 0 && roll(balance.LubricantChance)) { farm.Broken = true; return true; }
        }
        if (coolantSeconds > 0 && farm.CoolantWorkSeconds >= balance.CoolantIntervalSeconds - 0.00001)
        {
            farm.CoolantWorkSeconds = Math.Max(0, farm.CoolantWorkSeconds - balance.CoolantIntervalSeconds)
                % balance.CoolantIntervalSeconds;
            if (balance.CoolantChance > 0 && roll(balance.CoolantChance)) { farm.Broken = true; return true; }
        }
        return false;
    }

    public bool CheckBreakdown(EntityUid uid, CryptoFarmComponent farm, double lubricantSeconds, double coolantSeconds, CryptoFarmSettings settings)
    {
        if (farm.Broken) return true;
        if (!AdvanceBreakdown(farm, lubricantSeconds, coolantSeconds, chance => _repairRandom.Prob(chance), settings))
            return false;
        _popups.PopupEntity(Loc.GetString("dl-crypto-farm-short-circuit"), uid);
        return true;
    }

    public static void ResetBreakdown(CryptoFarmComponent farm)
    {
        farm.Broken = false;
        farm.LubricantWorkSeconds = 0;
        farm.CoolantWorkSeconds = 0;
    }

    private void OnRepairVerb(EntityUid uid, CryptoFarmComponent farm, GetVerbsEvent<AlternativeVerb> args)
    {
        if (!farm.Broken || !args.CanAccess || !args.CanInteract) return;
        var user = args.User;
        args.Verbs.Add(new AlternativeVerb
        {
            Text = Loc.GetString("dl-crypto-farm-repair-verb"),
            Act = () => OpenRepair(uid, farm, user),
        });
    }

    private void OnRepairHand(EntityUid uid, CryptoFarmComponent farm, InteractHandEvent args)
    {
        if (args.Handled || !farm.Broken) return;
        if (OpenRepair(uid, farm, args.User)) args.Handled = true;
    }

    internal bool CanRepair(EntityUid uid, CryptoFarmComponent farm, EntityUid user, ICommonSession session)
        => Exists(uid) && !EntityManager.IsQueuedForDeletion(uid) && !MetaData(uid).EntityPaused &&
           TryComp<CryptoFarmComponent>(uid, out var current) && ReferenceEquals(current, farm) && farm.Broken &&
           Exists(user) && session.AttachedEntity == user &&
           TryComp<ActorComponent>(user, out var actor) && actor.PlayerSession == session &&
           TryComp<MobStateComponent>(user, out var mob) && mob.CurrentState == MobState.Alive &&
           _repairActionBlocker.CanInteract(user, uid) && _interaction.InRangeUnobstructed(user, uid);

    private bool OpenRepair(EntityUid uid, CryptoFarmComponent farm, EntityUid user)
    {
        if (!TryComp<ActorComponent>(user, out var actor) || !CanRepair(uid, farm, user, actor.PlayerSession))
            return false;
        if (_repairSessions.TryGetValue(uid, out var existing))
        {
            if (existing.Valid())
            {
                if (existing.Repairer != user) Popup("repair-busy", uid, user);
                return true;
            }
            existing.Close();
        }
        // At most one active repair UI for each player and each farm.
        foreach (var old in _repairSessions.Values.ToArray())
            if (old.Repairer == user) old.Close();
        var eui = new CryptoFarmRepairEui(this, uid, farm, user, _repairRandom, _timing);
        _repairSessions[uid] = eui;
        _repairEuiManager.OpenEui(eui, actor.PlayerSession);
        return true;
    }

    private void UpdateRepairSessions()
    {
        if (_repairSessions.Count == 0 || _timing.RealTime < _nextRepairValidation) return;
        _nextRepairValidation = _timing.RealTime + TimeSpan.FromMilliseconds(250);
        foreach (var session in _repairSessions.Values.ToArray())
            if (!session.Valid()) session.Close();
    }

    internal void EndRepair(EntityUid uid, CryptoFarmRepairEui session)
    {
        if (_repairSessions.TryGetValue(uid, out var current) && ReferenceEquals(current, session))
            _repairSessions.Remove(uid);
    }

    internal bool FinishRepair(EntityUid uid, CryptoFarmComponent farm, EntityUid user, CryptoFarmRepairEui session)
    {
        if (!_repairSessions.TryGetValue(uid, out var current) || !ReferenceEquals(current, session) || !session.Valid())
            return false;
        ResetBreakdown(farm);
        Popup("repair-success", uid, user);
        return true;
    }
}
