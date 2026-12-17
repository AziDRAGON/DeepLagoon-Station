using Content.Client._DeepLagoon.Ahelp;
using Content.Shared.Administration;
using Content.Shared.CCVar;
using Content.Shared._DeepLagoon.Ahelp;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Client.UserInterface.Systems.Bwoink;

public sealed partial class AHelpUIController
{
    private readonly HashSet<long> _seenTicketNotices = new();
    private AhelpWindow? _ticketWindow;
    private AhelpSectionWindow? _sections;
    private Guid _overview;

    private void OpenSections()
    {
        if (_bwoinkSystem == null || _sections != null) return;
        var sections = new AhelpSectionWindow(mentor => OpenTicketWindow(mentor: mentor));
        _sections = sections;
        sections.OnClose += () =>
        {
            _sections = null;
            SetAHelpPressed(false);
            sections.Dispose();
        };
        sections.OpenCentered();
        SetAHelpPressed(true);
        RefreshSections();
    }

    private void RefreshSections()
    {
        if (_sections == null) return;
        _overview = Guid.NewGuid();
        _bwoinkSystem?.SendTicket(new AhelpRequest(AhelpAction.Overview, Guid.Empty, operation: _overview));
    }
    private string _ticketRound = "";
    private bool TicketMode => _config.GetCVar(CCVars.AhelpTickets);

    private void OnTicketRoundSnapshot(AhelpSnapshot snapshot)
    {
        if (_sections != null && snapshot.Operation == _overview)
            _sections.SetCounts(snapshot.AdminUnread, snapshot.MentorUnread);
        if (snapshot.Round.Length == 0 || snapshot.Round == _ticketRound) return;
        if (_ticketRound.Length > 0 || snapshot.Operation == Guid.Empty && snapshot.Error.Length == 0 && snapshot.Tickets.Length == 0)
        {
            _seenTicketNotices.Clear();
            UnreadAHelpRead();
        }
        _ticketRound = snapshot.Round;
    }

    private void OpenTicketWindow(NetUserId? player = null, bool mentor = false)
    {
        if (_bwoinkSystem == null || _playerManager.LocalUser is not { } user)
            return;
        _sections?.Close();
        if (_ticketWindow != null && _ticketWindow.Mentor != mentor) _ticketWindow.Dispose();
        if (_ticketWindow != null)
        {
            if (player.HasValue) _ticketWindow.FocusPlayer(player.Value.UserId);
            return;
        }
        _ticketWindow = new AhelpWindow(_bwoinkSystem, user.UserId, !mentor && _adminManager.HasFlag(AdminFlags.Adminhelp), mentor);
        _ticketWindow.TicketClosed += () =>
        {
            _ticketWindow = null;
            SetAHelpPressed(false);
        };
        _ticketWindow.OpenCentered();
        _ticketWindow.FocusPlayer(player?.UserId ?? Guid.Empty);
        SetAHelpPressed(true);
    }

    private void OnTicketNotice(AhelpNotice notice)
    {
        if (!TicketMode || !_seenTicketNotices.Add(notice.EventId))
            return;
        if (_seenTicketNotices.Count > 8192)
            _seenTicketNotices.Clear();
        if (notice.AdminSound && _bwoinkSoundEnabled)
        {
            _audio.PlayGlobal("/Audio/_DeepLagoon/Ahelp/oh-oh.ogg", Filter.Local(), false);
            _clyde.RequestWindowAttention();
        }
        if (notice.PlayerSound && _aHelpSound != null)
        {
            _audio.PlayGlobal(_aHelpSound, Filter.Local(), false);
            _clyde.RequestWindowAttention();
        }
        RefreshSections();
        if (notice.Ticket != Guid.Empty && (_ticketWindow == null || _ticketWindow.Mentor != notice.Mentor) && !notice.Remind)
            UnreadAHelpReceived();
    }
}
