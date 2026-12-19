using System.Linq;
using Content.Shared._DeepLagoon.Ahelp;

namespace Content.Server._DeepLagoon.Ahelp;

public sealed partial class AhelpStore
{
    private const long MentorReviewDelay = 24 * 60 * 60;

    // Both game and Discord write into this timeline. A player's upload reservation counts as activity.
    private const string LatestMentorConversation = """
        SELECT message.id FROM events message
        WHERE message.ticket=t.id AND message.kind='message' AND message.staff=0 AND message.id>t.assignment
            AND (message.author=t.player OR message.author=t.assignee AND
                (trim(message.text)<>'' OR message.data IS NOT NULL AND length(message.data)>0 OR message.mime=$loading))
        ORDER BY message.id DESC LIMIT 1
        """;

    private AhelpTicket UpdateMentorConversation(AhelpTicket ticket, bool answered, long now)
    {
        var reviewReply = ticket.Status == AhelpStatus.Claimed ? 0 : ticket.ReviewReply;
        if (answered == ticket.Answered && reviewReply == ticket.ReviewReply)
            return ticket;

        Execute("UPDATE tickets SET answered=$answered,review_reply=$reply WHERE id=$id",
            ("$answered", answered), ("$reply", reviewReply), ("$id", ticket.Id.ToString()));
        var updated = ticket with { Answered = answered, ReviewReply = reviewReply };
        if (ticket.ReviewReply != reviewReply)
            Add(updated, "review_resumed", Guid.Empty, "Система", "В тикете появились новые сообщения.", false,
                $"mentor-review-resumed:{Guid.NewGuid():N}", now);
        return updated;
    }

    public Result[] MarkMentorReviews(long now)
        => Write(() =>
        {
            var candidates = new List<(AhelpTicket Ticket, long Reply)>();
            using (var command = Command($"""
                SELECT {TicketColumns}, reply.id FROM tickets t
                JOIN events reply ON reply.id=({LatestMentorConversation})
                WHERE t.archived=0 AND t.mentor=1 AND t.status=1 AND t.answered=1 AND t.review_reply=0
                    AND t.created<=$cutoff AND reply.created<=$cutoff AND reply.author=t.assignee
                    AND (trim(reply.text)<>'' OR length(reply.data)>0)
                    AND NOT EXISTS(SELECT 1 FROM mentor_blocks b WHERE b.uid=t.assignee)
                ORDER BY reply.id LIMIT 30
                """, ("$loading", AhelpLimits.Loading), ("$cutoff", now - MentorReviewDelay)))
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                    candidates.Add((Ticket(rows), rows.GetInt64(14)));
            }

            var results = new List<Result>();
            foreach (var (ticket, reply) in candidates)
            {
                Execute("UPDATE tickets SET review_reply=$reply WHERE id=$id", ("$reply", reply), ("$id", ticket.Id.ToString()));
                results.Add(Add(ticket with { ReviewReply = reply }, "review_due", Guid.Empty, "Система",
                    "Автор не ответил за 24 часа.", false, $"mentor-review-due:{Guid.NewGuid():N}", now));
            }
            return results.ToArray();
        });

    // Recheck after importing pre-close Discord messages. A later reply returns the ticket to work.
    private bool RecheckMentorReview(AhelpTicket ticket, long now)
    {
        if (ticket.Assignee is not { } helper || IsBlocked(helper))
            return false;
        using var check = Command($"""
            SELECT 1 FROM tickets t JOIN events reply ON reply.id=({LatestMentorConversation})
            WHERE t.id=$id AND reply.id=$reply AND reply.author=t.assignee AND reply.created<=$cutoff
            """, ("$id", ticket.Id.ToString()), ("$reply", ticket.ReviewReply), ("$loading", AhelpLimits.Loading),
            ("$cutoff", now - MentorReviewDelay));
        return check.ExecuteScalar() != null;
    }

    private void RecordMentorWork(AhelpTicket ticket, long now, Guid? approvedBy = null)
    {
        Execute("""
            INSERT INTO mentor_work(ticket,player,mentor,completed,suspicious,approved_by)
            SELECT $ticket,$player,$helper,$now,EXISTS(SELECT 1 FROM mentor_work
                WHERE completed>=$since AND player=$helper AND mentor=$player)
                OR (SELECT COUNT(*) FROM mentor_work WHERE completed>=$since AND player=$player AND mentor=$helper)>=2,
                $approvedBy
            """, ("$ticket", ticket.Id.ToString()), ("$player", ticket.Player.ToString()), ("$helper", ticket.Assignee!.Value.ToString()),
            ("$since", now - MentorReviewDelay), ("$now", now), ("$approvedBy", approvedBy?.ToString()));
    }

    // Only the in-game mentor view is disabled. Discord has independent role checks.
    public bool MentorOffDuty(Guid actor)
    {
        lock (_lock)
        {
            using var check = Command("SELECT 1 FROM ahelp_state WHERE name=$key", ("$key", $"mentor-off:{actor}"));
            return check.ExecuteScalar() != null;
        }
    }

    private MentorAccess GameAccess(Guid actor, MentorAccess access)
        => access != MentorAccess.None && MentorOffDuty(actor) ? MentorAccess.None : access;

    public Result[] SetMentorOffDuty(Guid actor, bool offDuty, long now)
        => Write(() =>
        {
            if (!offDuty)
            {
                Execute("DELETE FROM ahelp_state WHERE name=$key", ("$key", $"mentor-off:{actor}"));
                return Array.Empty<Result>();
            }

            // Repeating deadmin must not release a later Discord assignment.
            if (Execute("INSERT OR IGNORE INTO ahelp_state(name,value) VALUES($key,'1')", ("$key", $"mentor-off:{actor}")) == 0)
                return Array.Empty<Result>();
            return AssignedMentorTickets().Where(t => t.Assignee == actor)
                .Select(t => ReleaseAssignment(t.Id, actor, now)).ToArray();
        });

    // A mentor cannot take their own ticket. They can still be reminded about anyone else's.
    public HashSet<Guid>? MentorReminderExclusions(long cutoff)
    {
        lock (_lock)
        {
            using var cmd = Command("""
                SELECT player FROM tickets
                WHERE mentor=1 AND status=0 AND queued<=$cutoff LIMIT 2
                """, ("$cutoff", cutoff));
            Guid? onlyAuthor;
            using (var rows = cmd.ExecuteReader())
            {
                if (!rows.Read()) return null;
                onlyAuthor = Guid.Parse(rows.GetString(0));
                if (rows.Read()) onlyAuthor = null;
            }
            var excluded = AssignedMentorTickets().Where(t => t.ReviewReply == 0).Select(t => t.Assignee!.Value).ToHashSet();
            if (onlyAuthor != null) excluded.Add(onlyAuthor.Value);
            return excluded;
        }
    }

    public AhelpTicket[] AssignedMentorTickets()
    {
        lock (_lock)
        {
            using var cmd = Command($"SELECT {TicketColumns} FROM tickets t WHERE t.mentor=1 AND t.status=1");
            using var reader = cmd.ExecuteReader();
            var tickets = new List<AhelpTicket>();
            while (reader.Read()) tickets.Add(Ticket(reader));
            return tickets.ToArray();
        }
    }

    public bool IsBlocked(Guid user, string? discord = null)
    {
        lock (_lock)
        {
            using var check = Command("SELECT 1 FROM mentor_blocks WHERE uid=$user OR discord=$discord",
                ("$user", user.ToString()), ("$discord", discord));
            return check.ExecuteScalar() != null;
        }
    }

    public (int Admin, int Mentor) Unread(Guid actor, bool admin, MentorAccess access)
    {
        lock (_lock)
        {
            access = GameAccess(actor, access);
            using var cmd = Command("""
                SELECT t.mentor,COUNT(*) FROM tickets t
                JOIN events e ON e.ticket=t.id LEFT JOIN reads r ON r.ticket=t.id AND r.reader=$actor
                WHERE t.status<2 AND (t.player=$actor OR t.mentor=0 AND $admin
                    OR t.mentor=1 AND ($lead OR $helper AND (t.status=0 OR t.assignee=$actor)))
                AND e.id>COALESCE(r.seen,0) AND e.author<>$actor AND e.kind IN ('created','message')
                AND (e.staff=0 OR t.mentor=0 AND $admin) GROUP BY t.mentor
                """, ("$actor", actor.ToString()), ("$admin", admin), ("$lead", access == MentorAccess.Lead),
                ("$helper", access != MentorAccess.None));
            using var rows = cmd.ExecuteReader();
            var counts = new int[2];
            while (rows.Read()) counts[rows.GetInt32(0)] = rows.GetInt32(1);
            return (counts[0], counts[1]);
        }
    }

    public Result MentorChange(Guid id, Guid actor, string name, MentorAccess access, AhelpAction action,
        string reason, string origin, long now, long assignment = 0, string? assigneeDiscord = null,
        Guid replacement = default, string? replacementName = null, bool discord = false, long reviewReply = 0)
        => Write(() =>
        {
            if (FindEvent(origin) is { } prior)
                return new Result("", prior);
            if (Find(id) is not { Mentor: true } ticket || ticket.Status >= AhelpStatus.Closing)
                return new Result("closed");
            if (!discord) access = GameAccess(actor, access);
            if (IsBlocked(actor)) access = MentorAccess.None;
            var author = ticket.Player == actor;
            var lead = access == MentorAccess.Lead;
            var responsible = ticket.Assignee == actor && access != MentorAccess.None;
            if (action is AhelpAction.Claim or AhelpAction.Reassign)
            {
                if (action == AhelpAction.Claim)
                {
                    if (author || access == MentorAccess.None) return new Result("forbidden");
                    if (ticket.Status != AhelpStatus.New) return new Result("already_claimed");
                    replacement = actor;
                    replacementName = name;
                }
                else if (!lead || author || replacement == Guid.Empty || replacement == ticket.Player ||
                         replacementName == null || IsBlocked(replacement) || !discord && MentorOffDuty(replacement) ||
                         ticket.Assignment != assignment)
                    return new Result("forbidden");

                // Use the claim event ID to bind a confirmation to this particular assignment.
                var claim = Add(ticket, "claimed", replacement, replacementName!,
                    action == AhelpAction.Reassign ? $"Назначил {name} ({actor})" : "", false, origin, now);
                Execute("""
                    UPDATE tickets SET assignee=$user,assignee_name=$name,status=1,answered=0,review_reply=0,assignment=$event WHERE id=$id
                    """, ("$id", id.ToString()), ("$user", replacement.ToString()), ("$name", replacementName),
                    ("$event", claim.Event!.Id));
                return new Result("", FindEvent(origin), true);
            }

            if (action == AhelpAction.Escalate && (author || responsible) && !ticket.Escalated)
            {
                Execute("UPDATE tickets SET escalated=1 WHERE id=$id", ("$id", id.ToString()));
                return Add(Find(id)!, "escalated", actor, name, "Приглашён главный ментор.", false, origin, now);
            }
            if (action == AhelpAction.Close && author)
                return Close(ticket, AhelpStatus.Closed, actor, name, "Отменено автором.", origin, now);
            if (action is AhelpAction.ReviewPay or AhelpAction.ReviewClose)
            {
                if (!lead || author || responsible) return new Result("forbidden");
                if (ticket.Assignment != assignment || reviewReply == 0 || ticket.ReviewReply != reviewReply ||
                    !RecheckMentorReview(ticket, now))
                    return new Result("review_changed");
                if (string.IsNullOrWhiteSpace(reason)) return new Result("reason_required");
                var paid = action == AhelpAction.ReviewPay;
                var outcome = paid ? AhelpStatus.Resolved : AhelpStatus.Closed;
                var result = Close(ticket, outcome, actor, name, $"Автор не ответил за 24 часа. {reason}",
                    origin, now, mentorReview: true);
                if (paid && result.Event!.Ticket.Status == AhelpStatus.Resolved)
                    RecordMentorWork(ticket, now, actor);
                return result;
            }
            if (action == AhelpAction.Resolve && lead && !author && !responsible && ticket.Assignment == assignment)
            {
                if (ticket.ReviewReply != 0) return new Result("review_changed");
                if (string.IsNullOrWhiteSpace(reason)) return new Result("reason_required");
                return Close(ticket, AhelpStatus.Closed, actor, name, reason, origin, now);
            }
            if (ticket.Assignee is not { } helper || assignment != ticket.Assignment || assignment == 0)
                return new Result("assignment_changed");
            if (action == AhelpAction.Accept && author && helper != actor && ticket.Answered && !IsBlocked(helper))
            {
                RecordMentorWork(ticket, now);
                return Close(ticket, AhelpStatus.Resolved, actor, name, "Автор подтвердил помощь.", origin, now);
            }
            if (action == AhelpAction.Suspend && lead && !responsible && !author)
            {
                if (string.IsNullOrWhiteSpace(reason)) return new Result("reason_required");
                Execute("INSERT OR REPLACE INTO mentor_blocks VALUES($user,$discord,$actor,$reason,$now)",
                    ("$user", helper.ToString()), ("$discord", assigneeDiscord), ("$actor", actor.ToString()),
                    ("$reason", reason), ("$now", now));
            }
            else if (action != AhelpAction.Release || !(author || responsible || lead))
                return new Result("forbidden");
            Execute("""
                UPDATE tickets SET status=0,assignee=NULL,assignee_name=NULL,assignment=0,answered=0,review_reply=0,queued=$now WHERE id=$id
                """, ("$now", now), ("$id", id.ToString()));
            return Add(Find(id)!, "released", actor, name, "", false, origin, now);
        });

    // A transfer is requested by the author. Copy public messages only, never staff events.
    public Result Forward(Guid id, Guid actor, string name, string origin, long now, int round)
        => Write(() =>
        {
            if (FindEvent(origin) is { } prior) return new Result("", prior);
            if (Find(id) is not { Mentor: true, Status: < AhelpStatus.Closing } source || source.Player != actor)
                return new Result("forbidden");
            var target = Find(Guid.Empty, actor);
            if (target?.Status >= AhelpStatus.Closing) return new Result("closed");
            using var sent = Command("SELECT 1 FROM events WHERE origin=$origin", ("$origin", $"forward:{id}"));
            if (sent.ExecuteScalar() != null) return new Result("already_forwarded");
            var adminId = target?.Id ?? Guid.NewGuid();
            if (target == null)
                Execute("""
                    INSERT INTO tickets(id,player,player_name,status,created,queued,round,round_number)
                    VALUES ($id,$player,$name,0,$now,$now,COALESCE((SELECT value FROM ahelp_state WHERE name='round'),''),$round)
                    """, ("$id", adminId.ToString()), ("$player", actor.ToString()), ("$name", name), ("$now", now), ("$round", round));
            var first = Add(Find(adminId)!, target == null ? "created" : "message", actor, name,
                $"Передано автором из MHelp #{source.Number}.", false, origin, now);
            Execute("""
                INSERT INTO events(ticket,kind,author,author_name,text,staff,created,origin,file,mime,data)
                SELECT $admin,'message',author,author_name,text,0,created,'copy:'||id,file,mime,data FROM events
                WHERE ticket=$source AND staff=0 AND kind IN ('created','message') AND (mime IS NULL OR mime<>$loading) ORDER BY id
                """, ("$admin", adminId.ToString()), ("$source", id.ToString()), ("$loading", AhelpLimits.Loading));
            Add(UpdateMentorConversation(source, source.Answered, now), "message", actor, name, $"Переписка передана в AHelp #{first.Event!.Ticket.Number}.",
                false, $"forward:{id}", now);
            return first;
        });
}
