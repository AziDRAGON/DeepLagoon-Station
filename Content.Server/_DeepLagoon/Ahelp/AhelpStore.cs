using System.Linq;
using Content.Shared._DeepLagoon.Ahelp;
using Microsoft.Data.Sqlite;

namespace Content.Server._DeepLagoon.Ahelp;

public sealed partial class AhelpStore : IDisposable
{
    public sealed record Entry(long Id, AhelpTicket Ticket, string Kind, AhelpLine Line, string Origin);
    public sealed record Attachment(string Name, string Mime, byte[] Bytes);
    public sealed record Result(string Error, Entry? Event = null, bool Applied = false);
    public sealed record RelayState(string Round, Entry[] Events, Guid[] Tickets);

    private const string TicketColumns = "t.id,t.number,t.player,t.player_name,t.assignee,t.assignee_name,t.status,t.created,t.round_number,t.mentor,t.escalated,t.assignment,t.answered,t.review_reply";
    private const string EventColumns = "e.id,e.kind,e.author,e.author_name,e.text,e.staff,e.created,e.file,e.mime,e.origin";
    private readonly SqliteConnection _connection;
    private readonly object _lock = new();
    private SqliteTransaction? _transaction;

    public AhelpStore(string path)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _connection.Open();
        _connection.CreateFunction("ahelp_lower", (string value) => value.ToLowerInvariant());
        using var schema = Command("""
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS tickets(
                number INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, player TEXT NOT NULL,
                player_name TEXT NOT NULL, assignee TEXT, assignee_name TEXT, status INTEGER NOT NULL,
                created INTEGER NOT NULL, queued INTEGER NOT NULL, relay INTEGER NOT NULL DEFAULT 0,
                outcome INTEGER, reason TEXT, terminal INTEGER, round_closed INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS events(
                id INTEGER PRIMARY KEY AUTOINCREMENT, ticket TEXT NOT NULL REFERENCES tickets(id), kind TEXT NOT NULL,
                author TEXT NOT NULL, author_name TEXT NOT NULL, text TEXT NOT NULL, staff INTEGER NOT NULL,
                created INTEGER NOT NULL, origin TEXT NOT NULL UNIQUE, file TEXT, mime TEXT, data BLOB,
                rewarded INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS ticket_events ON events(ticket,id);
            CREATE TABLE IF NOT EXISTS reads(
                ticket TEXT NOT NULL REFERENCES tickets(id), reader TEXT NOT NULL, seen INTEGER NOT NULL,
                PRIMARY KEY(ticket,reader));
            CREATE TABLE IF NOT EXISTS relay_delivery(
                event INTEGER PRIMARY KEY REFERENCES events(id), done INTEGER NOT NULL, retry INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS relay_media(
                event INTEGER PRIMARY KEY REFERENCES events(id), retry INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS ahelp_state(name TEXT PRIMARY KEY,value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pending_rewards(event INTEGER PRIMARY KEY,ticket TEXT NOT NULL,
                number INTEGER NOT NULL,author TEXT NOT NULL);
            """);
        schema.ExecuteNonQuery();
        Write(() =>
        {
            foreach (var (name, definition) in new[] { ("mentor", "INTEGER NOT NULL DEFAULT 0"),
                         ("escalated", "INTEGER NOT NULL DEFAULT 0"), ("assignment", "INTEGER NOT NULL DEFAULT 0"),
                         ("answered", "INTEGER NOT NULL DEFAULT 0"), ("review_reply", "INTEGER NOT NULL DEFAULT 0"),
                         ("archived", "INTEGER NOT NULL DEFAULT 0"), ("round", "TEXT NOT NULL DEFAULT ''"), ("round_number", "INTEGER NOT NULL DEFAULT 0") })
            {
                using var check = Command("SELECT 1 FROM pragma_table_info('tickets') WHERE name=$name", ("$name", name));
                if (check.ExecuteScalar() == null)
                {
                    Execute($"ALTER TABLE tickets ADD COLUMN {name} {definition}");
                    if (name == "round")
                        Execute("UPDATE tickets SET round=COALESCE((SELECT value FROM ahelp_state WHERE name='round'),'')");
                }
            }
            Execute("""
                CREATE INDEX IF NOT EXISTS ahelp_archive_date ON tickets(status,created,number);
                CREATE INDEX IF NOT EXISTS ahelp_archive_active ON tickets(archived,status);
                """);
            using var column = Command("SELECT 1 FROM pragma_table_info('tickets') WHERE name='round_closed'");
            if (column.ExecuteScalar() == null)
                Execute("ALTER TABLE tickets ADD COLUMN round_closed INTEGER NOT NULL DEFAULT 0");
            InitializeWorkStatistics();
            Execute("""
                CREATE TABLE IF NOT EXISTS mentor_blocks(uid TEXT PRIMARY KEY, discord TEXT, actor TEXT NOT NULL, reason TEXT NOT NULL, created INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS mentor_work(ticket TEXT PRIMARY KEY, player TEXT NOT NULL, mentor TEXT NOT NULL,
                    completed INTEGER NOT NULL, suspicious INTEGER NOT NULL, approved_by TEXT);
                CREATE INDEX IF NOT EXISTS mentor_pairs ON mentor_work(player,mentor,completed);
                DROP INDEX IF EXISTS active_ahelp_current;
                CREATE UNIQUE INDEX IF NOT EXISTS active_ahelp_kind ON tickets(player,mentor) WHERE status<3 AND round_closed=0;
                DROP INDEX IF EXISTS active_ahelp;
                """);
            using var approval = Command("SELECT 1 FROM pragma_table_info('mentor_work') WHERE name='approved_by'");
            if (approval.ExecuteScalar() == null)
                Execute("ALTER TABLE mentor_work ADD COLUMN approved_by TEXT");
            return 0;
        });
    }

    internal static AhelpStore OpenForServer(string path, long now, string? round = null)
    {
        var store = new AhelpStore(path);
        try
        {
            store.ResetRound(round ?? Guid.NewGuid().ToString("N"), now, "Сервер перезапущен.");
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    public void ResetRound(string round, long now = 0, string reason = "Раунд завершён.") => Write(() =>
    {
        if (now == 0) now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Keep the journal and attachment bytes; transport work belongs to the old round.
        var active = ReadEvents("e.id=(SELECT MAX(id) FROM events WHERE ticket=t.id) AND t.archived=0 AND t.mentor=0 AND t.status<3");
        foreach (var entry in active)
        {
            var ticket = entry.Ticket;
            if (ticket.Status == AhelpStatus.Closing)
            {
                var closing = ReadEvents("e.ticket=$id AND e.kind='closing' ORDER BY e.id DESC LIMIT 1", ("$id", ticket.Id.ToString())).Single();
                Execute("UPDATE tickets SET status=outcome,terminal=$now WHERE id=$id", ("$id", ticket.Id.ToString()), ("$now", now));
                Add(Find(ticket.Id)!, "finished", closing.Line.Author, closing.Line.AuthorName, closing.Line.Text,
                    false, $"final:{ticket.Id}", now);
            }
            else
            {
                Execute("UPDATE tickets SET relay=0 WHERE id=$id", ("$id", ticket.Id.ToString()));
                Close(ticket, AhelpStatus.Closed, Guid.Empty, "Система", reason, $"archive:{ticket.Id}", now, roundClosed: true);
            }
        }
        Execute("""
            UPDATE tickets SET archived=1,round_closed=1 WHERE archived=0 AND (mentor=0 OR status>=3 AND EXISTS(
                SELECT 1 FROM events e JOIN relay_delivery d ON d.event=e.id WHERE e.ticket=tickets.id AND e.kind='finished' AND d.done=1));
            DELETE FROM relay_media WHERE event IN (SELECT e.id FROM events e JOIN tickets t ON e.ticket=t.id WHERE t.archived=1);
            DELETE FROM relay_delivery WHERE event IN (SELECT e.id FROM events e JOIN tickets t ON e.ticket=t.id WHERE t.archived=1);
            INSERT INTO ahelp_state(name,value) VALUES('round',$round)
            ON CONFLICT(name) DO UPDATE SET value=excluded.value;
            """, ("$round", round));
        return true;
    });

    public RelayState RelayBatch(bool media, long now, bool includeMentor = true)
    {
        lock (_lock)
        {
            using var round = Command("SELECT value FROM ahelp_state WHERE name='round'");
            var epoch = round.ExecuteScalar() as string ?? "";
            var tickets = new List<Guid>();
            using (var command = Command("SELECT id FROM tickets WHERE status<3"))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read()) tickets.Add(Guid.Parse(reader.GetString(0)));
            }
            return new RelayState(epoch, media ? PendingMedia(now, includeMentor) : Pending(now, includeMentor), tickets.ToArray());
        }
    }

    private SqliteCommand Command(string sql, params (string Key, object? Value)[] values)
    {
        var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = sql;
        foreach (var (key, value) in values)
            cmd.Parameters.AddWithValue(key, value ?? DBNull.Value);
        return cmd;
    }

    private int Execute(string sql, params (string, object?)[] values)
    {
        using var command = Command(sql, values);
        return command.ExecuteNonQuery();
    }

    private T Write<T>(Func<T> operation)
    {
        lock (_lock)
        {
            using var transaction = _connection.BeginTransaction();
            _transaction = transaction;
            try
            {
                var result = operation();
                transaction.Commit();
                return result;
            }
            finally { _transaction = null; }
        }
    }

    private static AhelpTicket Ticket(SqliteDataReader row, int index = 0)
        => new(Guid.Parse(row.GetString(index)), row.GetInt64(index + 1), Guid.Parse(row.GetString(index + 2)),
            row.GetString(index + 3), row.IsDBNull(index + 4) ? null : Guid.Parse(row.GetString(index + 4)),
            row.IsDBNull(index + 5) ? null : row.GetString(index + 5), (AhelpStatus) row.GetInt32(index + 6),
            row.GetInt64(index + 7), RoundNumber: row.GetInt32(index + 8), Mentor: row.GetBoolean(index + 9),
            Escalated: row.GetBoolean(index + 10), Assignment: row.GetInt64(index + 11), Answered: row.GetBoolean(index + 12),
            ReviewReply: row.GetInt64(index + 13));

    private static Entry Event(SqliteDataReader row)
        => new(row.GetInt64(0), Ticket(row, 10), row.GetString(1),
            new AhelpLine(row.GetInt64(0), Guid.Parse(row.GetString(2)), row.GetString(3), row.GetString(4),
                row.GetBoolean(5), row.GetInt64(6), row.IsDBNull(7) ? null : row.GetString(7),
                row.IsDBNull(8) ? null : row.GetString(8)), row.GetString(9));

    private Entry? FindEvent(string origin)
    {
        using var cmd = Command($"SELECT {EventColumns},{TicketColumns} FROM events e JOIN tickets t ON e.ticket=t.id WHERE e.origin=$origin",
            ("$origin", origin));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? Event(rows) : null;
    }

    private AhelpTicket? Find(Guid id, Guid player = default, bool mentor = false)
    {
        using var cmd = id == Guid.Empty
            ? Command($"SELECT {TicketColumns} FROM tickets t WHERE t.player=$player AND t.mentor=$mentor AND t.status<3 AND t.round_closed=0", ("$player", player.ToString()), ("$mentor", mentor))
            : Command($"SELECT {TicketColumns} FROM tickets t WHERE t.id=$id", ("$id", id.ToString()));
        using var rows = cmd.ExecuteReader();
        return rows.Read() ? Ticket(rows) : null;
    }

    public AhelpTicket? Get(Guid id)
    {
        lock (_lock) return Find(id);
    }

    public Entry? GetEvent(string origin)
    {
        lock (_lock) return FindEvent(origin);
    }

    private Result Add(AhelpTicket ticket, string kind, Guid actor, string name, string text, bool staff,
        string origin, long now, Attachment? file = null)
    {
        using var cmd = Command("""
            INSERT INTO events(ticket,kind,author,author_name,text,staff,origin,created,file,mime,data)
            VALUES ($ticket,$kind,$actor,$name,$text,$staff,$origin,$at,$file,$mime,$data) RETURNING id
            """, ("$ticket", ticket.Id.ToString()), ("$kind", kind), ("$actor", actor.ToString()), ("$name", name),
            ("$text", text), ("$staff", staff), ("$origin", origin), ("$at", now), ("$file", file?.Name),
            ("$mime", file?.Mime), ("$data", file?.Bytes));
        var id = (long) cmd.ExecuteScalar()!;
        return new Result("", new Entry(id, ticket, kind, new AhelpLine(id, actor, name, text, staff, now, file?.Name, file?.Mime), origin), true);
    }

    public Result Send(Guid id, Guid player, string playerName, Guid actor, string name, bool admin, bool staff,
        string text, string origin, long now, Attachment? file = null, bool drain = false, Func<bool>? currentRound = null, int roundNumber = 0, bool mentor = false, MentorAccess access = MentorAccess.None, bool discord = false)
        => Write(() =>
        {
            if (FindEvent(origin) is { } prior)
                return new Result("", prior);
            if (currentRound != null && !currentRound())
                return new Result("closed");
            var ticket = Find(id, player, mentor);
            if (ticket != null && ticket.Mentor != mentor || mentor && (staff || admin || ticket == null && player != actor))
                return new Result("forbidden");
            if (ticket == null)
            {
                if (id != Guid.Empty || player == Guid.Empty || staff || player != actor && !admin)
                    return new Result("forbidden");
                id = Guid.NewGuid();
                var assignee = admin && player != actor ? actor : (Guid?) null;
                Execute("""
                    INSERT INTO tickets(id,player,player_name,assignee,assignee_name,status,created,queued,round,round_number,mentor)
                    VALUES ($id,$player,$playerName,$assignee,$assigneeName,$status,$now,$now,COALESCE((SELECT value FROM ahelp_state WHERE name='round'),''),$roundNumber,$mentor)
                    """, ("$id", id.ToString()), ("$player", player.ToString()), ("$playerName", playerName),
                    ("$assignee", assignee?.ToString()), ("$assigneeName", assignee == null ? null : name),
                    ("$status", assignee == null ? 0 : 1), ("$now", now), ("$roundNumber", roundNumber), ("$mentor", mentor));
                return Add(Find(id)!, "created", actor, name, text, false, origin, now, file);
            }

            if (ticket.Status >= AhelpStatus.Closing && (!drain || ticket.Status != AhelpStatus.Closing))
                return new Result("closed");
            if (mentor && actor != ticket.Player)
            {
                if (!discord) access = GameAccess(actor, access);
                if (ticket.Assignee != actor || access == MentorAccess.None || IsBlocked(actor))
                    return new Result("forbidden");
                var answered = ticket.Answered || !string.IsNullOrWhiteSpace(text) || file?.Bytes.Length > 0;
                ticket = UpdateMentorConversation(ticket, answered, now);
                return Add(ticket, "message", actor, name, text, false, origin, now, file);
            }
            if (admin && actor != ticket.Player && ticket.Status == AhelpStatus.New)
            {
                Execute("UPDATE tickets SET status=1,assignee=$actor,assignee_name=$name WHERE id=$id",
                    ("$actor", actor.ToString()), ("$name", name), ("$id", ticket.Id.ToString()));
                ticket = Find(ticket.Id)!;
                Add(ticket, "claimed", actor, name, "", false, origin + ":claim", now);
            }
            if (staff ? !admin : actor != ticket.Player && !admin)
                return new Result("forbidden");
            if (mentor)
                ticket = UpdateMentorConversation(ticket, ticket.Answered, now);
            return Add(ticket, "message", actor, name, text, staff, origin, now, file);
        });

    public Result CompleteAttachment(string origin, Attachment? attachment)
        => Write(() =>
        {
            var entry = FindEvent(origin);
            if (entry == null)
                return new Result("missing");
            var retry = entry.Line.Mime == AhelpLimits.Failed && attachment != null;
            if (entry.Line.Mime != AhelpLimits.Loading && !retry)
                return new Result("", entry);
            Execute("UPDATE events SET file=$file,mime=$mime,data=$data WHERE id=$id",
                ("$id", entry.Id), ("$file", attachment?.Name ?? entry.Line.File),
                ("$mime", attachment?.Mime ?? AhelpLimits.Failed), ("$data", attachment?.Bytes));
            if (attachment != null && entry.Ticket.Mentor && entry.Line.Author == entry.Ticket.Assignee &&
                entry.Ticket.Assignment < entry.Id && entry.Ticket.Status == AhelpStatus.Claimed)
                Execute("UPDATE tickets SET answered=1 WHERE id=$id", ("$id", entry.Ticket.Id.ToString()));
            if (retry && entry.Ticket.Status < AhelpStatus.Closing && !origin.StartsWith("discord:", StringComparison.Ordinal))
                Execute("INSERT OR IGNORE INTO relay_media(event) VALUES($id)", ("$id", entry.Id));
            return new Result("", FindEvent(origin), true);
        });

    public Result[] ExpireAttachments(long cutoff)
        => Write(() => ReadEvents("e.mime=$mime AND e.created<=$cutoff", ("$mime", AhelpLimits.Loading), ("$cutoff", cutoff))
            .Select(entry =>
            {
                Execute("UPDATE events SET mime=$mime,data=NULL WHERE id=$id", ("$id", entry.Id), ("$mime", AhelpLimits.Failed));
                return new Result("", FindEvent(entry.Origin), true);
            }).ToArray());

    public Result Change(Guid id, Guid actor, string name, AhelpAction action, string reason, string origin, long now)
        => Write(() =>
        {
            if (FindEvent(origin) is { } prior)
                return new Result("", prior);
            var ticket = Find(id);
            if (ticket == null)
                return new Result("missing");
            if (ticket.Mentor || action is not (AhelpAction.Claim or AhelpAction.Resolve or AhelpAction.Close or AhelpAction.Reject))
                return new Result("forbidden");
            if (action == AhelpAction.Claim)
            {
                if (ticket.Player == actor)
                    return new Result("forbidden");
                if (ticket.Status != AhelpStatus.New)
                    return new Result("already_claimed");
                Execute("UPDATE tickets SET status=1,assignee=$actor,assignee_name=$name WHERE id=$id",
                    ("$actor", actor.ToString()), ("$name", name), ("$id", id.ToString()));
                return Add(Find(id)!, "claimed", actor, name, "", false, origin, now);
            }

            if (ticket.Status != AhelpStatus.Claimed)
                return new Result("not_claimed");
            if (ticket.Assignee != actor)
                return new Result("forbidden");
            var outcome = action switch
            {
                AhelpAction.Resolve => AhelpStatus.Resolved,
                AhelpAction.Reject => AhelpStatus.Rejected,
                AhelpAction.Close => AhelpStatus.Closed,
                _ => throw new ArgumentOutOfRangeException(nameof(action)),
            };
            if (action == AhelpAction.Reject && string.IsNullOrWhiteSpace(reason))
                return new Result("reason_required");
            return Close(ticket, outcome, actor, name, reason, origin, now);
        });

    public Result CloseByPlayer(Guid id, Guid actor, string name, string origin, long now)
        => Write(() =>
        {
            if (FindEvent(origin) is { } prior)
                return new Result("", prior);
            var ticket = Find(id);
            if (ticket == null)
                return new Result("missing");
            if (ticket.Player != actor)
                return new Result("forbidden");
            if (ticket.Status >= AhelpStatus.Closing)
                return new Result("closed");
            return Close(ticket, AhelpStatus.Closed, actor, name, "Закрыто игроком.", origin, now);
        });

    private Result Close(AhelpTicket ticket, AhelpStatus outcome, Guid actor, string name, string reason, string origin,
        long now, bool roundClosed = false, bool mentorReview = false)
    {
        if (!ticket.Mentor && actor == ticket.Assignee && actor != ticket.Player && actor != Guid.Empty &&
            outcome is AhelpStatus.Resolved or AhelpStatus.Rejected && now >= WorkStatisticsStart)
            InsertWork(new(ticket.Id, actor, (int) outcome, now));
        Execute("""
            UPDATE tickets SET status=CASE WHEN relay=1 THEN 2 ELSE $outcome END,round_closed=$roundClosed,
            outcome=$outcome,reason=$reason,terminal=CASE WHEN relay=0 THEN $now ELSE NULL END,
            review_reply=CASE WHEN $review AND relay=1 THEN review_reply ELSE 0 END WHERE id=$id
            """, ("$id", ticket.Id.ToString()), ("$outcome", (int) outcome), ("$roundClosed", roundClosed),
            ("$reason", reason), ("$now", now), ("$review", mentorReview));
        var updated = Find(ticket.Id)!;
        return Add(updated, updated.Status == AhelpStatus.Closing ? "closing" : "finished", actor, name, reason, false, origin, now);
    }

    internal Result[] CloseOpenTickets(string reason, long now)
        => Write(() =>
        {
            var open = new List<AhelpTicket>();
            using (var cmd = Command($"SELECT {TicketColumns} FROM tickets t WHERE t.mentor=0 AND t.status<2 ORDER BY t.number"))
            using (var rows = cmd.ExecuteReader())
            {
                while (rows.Read())
                    open.Add(Ticket(rows));
            }
            return open.Select(ticket => Close(ticket, AhelpStatus.Closed, Guid.Empty, "Система", reason,
                $"round-close:{ticket.Id}", now, roundClosed: true)).ToArray();
        });

    public Result Complete(Guid id, long now, long closingEvent = 0)
        => Write(() =>
        {
            var ticket = Find(id);
            if (ticket?.Status != AhelpStatus.Closing)
                return new Result("");
            using var cmd = Command("""
                SELECT author,author_name,text,id FROM events WHERE ticket=$id AND kind='closing' ORDER BY id DESC LIMIT 1
                """, ("$id", id.ToString()));
            Guid actor;
            string name;
            string reason;
            using (var rows = cmd.ExecuteReader())
            {
                if (!rows.Read())
                    throw new InvalidOperationException("Closing ahelp ticket has no closing event");
                if (closingEvent != 0 && rows.GetInt64(3) != closingEvent)
                    return new Result("");
                actor = Guid.Parse(rows.GetString(0));
                name = rows.GetString(1);
                reason = rows.GetString(2);
            }
            if (ticket.ReviewReply != 0 && !RecheckMentorReview(ticket, now))
            {
                Execute("UPDATE tickets SET status=1,outcome=NULL,reason=NULL,review_reply=0 WHERE id=$id", ("$id", id.ToString()));
                return Add(Find(id)!, "review_cancelled", Guid.Empty, "Система", "Проверка отменена. Тикет снова в работе.",
                    false, $"mentor-review-cancelled:{Guid.NewGuid():N}", now);
            }
            Execute("UPDATE tickets SET status=outcome,terminal=$now,review_reply=0 WHERE id=$id", ("$now", now), ("$id", id.ToString()));
            var finished = Find(id)!;
            if (ticket.ReviewReply != 0 && finished.Status == AhelpStatus.Resolved)
                RecordMentorWork(ticket, now, actor);
            return Add(finished, "finished", actor, name, reason, false, $"final:{id}", now);
        });

    public bool Reserve(Guid id)
    {
        lock (_lock)
            return Execute("UPDATE tickets SET relay=1 WHERE id=$id AND status<2", ("$id", id.ToString())) == 1;
    }

    public Result Release(Guid ticket, Guid assignee, long now)
        => Write(() => ReleaseAssignment(ticket, assignee, now));

    private Result ReleaseAssignment(Guid ticket, Guid assignee, long now)
    {
        if (Execute("""
            UPDATE tickets SET status=0,assignee=NULL,assignee_name=NULL,assignment=0,answered=0,review_reply=0,queued=$now
            WHERE id=$id AND status=1 AND assignee=$actor
            """, ("$id", ticket.ToString()), ("$actor", assignee.ToString()), ("$now", now)) == 0)
            return new Result("");
        return Add(Find(ticket)!, "released", Guid.Empty, "", "", false, $"release:{Guid.NewGuid()}", now);
    }

    public Result Presence(Guid player, string name, string text, long now)
        => Write(() => Find(Guid.Empty, player) is { Status: < AhelpStatus.Closing } ticket
            ? Add(ticket, "message", Guid.Empty, name, text, true, $"presence:{Guid.NewGuid()}", now)
            : new Result(""));

    public HashSet<Guid>? ReminderAssignees(long cutoff)
    {
        lock (_lock)
        {
            using var cmd = Command("""
                SELECT DISTINCT active.assignee
                FROM (SELECT 1 FROM tickets WHERE mentor=0 AND status=$new AND queued<=$cutoff LIMIT 1)
                LEFT JOIN tickets active ON active.mentor=0 AND active.status=$claimed AND active.assignee IS NOT NULL
                """, ("$cutoff", cutoff), ("$new", (int) AhelpStatus.New), ("$claimed", (int) AhelpStatus.Claimed));
            using var rows = cmd.ExecuteReader();
            if (!rows.Read())
                return null;

            var assignees = new HashSet<Guid>();
            do
            {
                if (!rows.IsDBNull(0))
                    assignees.Add(Guid.Parse(rows.GetString(0)));
            } while (rows.Read());
            return assignees;
        }
    }

    public AhelpSnapshot Read(Guid actor, bool admin, Guid ticket, Guid player, long before, string error = "", Guid operation = default,
        bool history = false, string search = "", long start = 0, long end = 0, long historyBefore = 0, bool mentor = false, MentorAccess access = MentorAccess.None)
        => Write(() =>
        {
            admin &= !mentor;
            if (mentor) access = GameAccess(actor, access);
            var lead = mentor && access == MentorAccess.Lead;
            var queue = mentor && access != MentorAccess.None && !history;
            var tickets = new List<AhelpTicket>();
            var order = history ? "t.number DESC" : "t.status,t.created";
            using (var cmd = Command($"""
                SELECT {TicketColumns},EXISTS(SELECT 1 FROM events e WHERE e.ticket=t.id AND ($admin OR e.staff=0)
                AND (t.mentor=0 OR e.kind IN ('created','message')) AND e.author<>$actor AND e.id>COALESCE((SELECT seen FROM reads WHERE ticket=t.id AND reader=$actor),0))
                FROM tickets t WHERE t.mentor=$mentor AND ($history AND t.status>=3 OR NOT $history AND t.status<3)
                AND ($admin OR $lead OR $queue AND (t.status=0 OR t.assignee=$actor) OR t.player=$actor AND ($history OR t.round_closed=0))
                AND (NOT $history OR ($search='' OR instr(ahelp_lower(t.player_name),ahelp_lower($search))>0 OR CAST(t.number AS TEXT)=$search OR t.player=$search)
                    AND ($start=0 OR t.created>=$start) AND ($end=0 OR t.created<$end) AND ($cursor=0 OR t.number<$cursor))
                ORDER BY {order} LIMIT CASE WHEN $history THEN 101 ELSE 500 END
                """, ("$mentor", mentor), ("$lead", lead), ("$queue", queue), ("$admin", admin), ("$actor", actor.ToString()), ("$history", history), ("$search", search), ("$start", start), ("$end", end), ("$cursor", historyBefore)))
            using (var rows = cmd.ExecuteReader())
            {
                while (rows.Read())
                {
                    var item = Ticket(rows) with { Unread = rows.GetBoolean(14) };
                    if (mentor && !lead && item.Player != actor && item.Assignee != actor)
                        item = item with { Player = Guid.Empty, PlayerName = "", RoundNumber = 0 };
                    tickets.Add(item);
                }
            }
            var nextHistory = history && tickets.Count > 100 ? tickets[99].Number : 0;
            if (history && tickets.Count > 100) tickets.RemoveAt(100);
            var selected = history ? (ticket == Guid.Empty ? null : Find(ticket)) :
                mentor ? (ticket == Guid.Empty ? tickets.FirstOrDefault(t => t.Player == actor) : tickets.FirstOrDefault(t => t.Id == ticket)) :
                admin ? (ticket != Guid.Empty ? Find(ticket) : Find(Guid.Empty, player)) : tickets.FirstOrDefault();
            if (selected is null || selected.Mentor != mentor || !admin && !lead && selected.Player != actor &&
                !(queue && selected.Assignee == actor) ||
                (history ? selected.Status < AhelpStatus.Resolved : selected.Status >= AhelpStatus.Resolved))
                return new AhelpSnapshot(true, tickets.ToArray(), null, [], 0, error, operation, historyBefore: nextHistory, mentor: mentor, access: access);
            var lines = new List<AhelpLine>();
            using (var cmd = Command($"""
                SELECT {EventColumns},{TicketColumns} FROM events e JOIN tickets t ON e.ticket=t.id
                WHERE e.ticket=$id AND ($admin OR e.staff=0)
                AND (e.kind IN ('created','message') OR $history AND e.kind='finished' AND e.text<>'')
                AND ($before=0 OR e.id<$before) ORDER BY e.id DESC LIMIT $limit
                """, ("$id", selected.Id.ToString()), ("$admin", admin), ("$history", history),
                    ("$before", before), ("$limit", AhelpLimits.Page + 1)))
            using (var rows = cmd.ExecuteReader())
            {
                while (rows.Read())
                    lines.Add(Event(rows).Line);
            }
            var more = lines.Count > AhelpLimits.Page;
            if (more) lines.RemoveAt(lines.Count - 1);
            if (before == 0 && lines.Count > 0)
            {
                Execute("""
                    INSERT INTO reads VALUES ($ticket,$actor,$seen)
                    ON CONFLICT(ticket,reader) DO UPDATE SET seen=MAX(seen,excluded.seen)
                    """, ("$ticket", selected.Id.ToString()), ("$actor", actor.ToString()), ("$seen", lines[0].Id));
                var index = tickets.FindIndex(t => t.Id == selected.Id);
                if (index >= 0) tickets[index] = tickets[index] with { Unread = false };
            }
            lines.Reverse();
            return new AhelpSnapshot(true, tickets.ToArray(), selected, lines.ToArray(), more ? lines[0].Id : 0, error, operation, historyBefore: nextHistory, mentor: mentor, access: access);
        });

    public Attachment? ReadAttachment(long id, Guid actor, bool admin, bool relay, MentorAccess access = MentorAccess.None)
    {
        lock (_lock)
        {
            if (!relay) access = GameAccess(actor, access);
            using var cmd = Command("""
                SELECT e.file,e.mime,e.data FROM events e JOIN tickets t ON e.ticket=t.id
                WHERE e.id=$id AND e.data IS NOT NULL AND length(e.data)>0
                AND ($relay OR t.mentor=0 AND $admin OR t.player=$actor AND e.staff=0 OR
                    t.mentor=1 AND e.staff=0 AND ($lead OR $mentor AND t.assignee=$actor AND t.status<2))
                """, ("$id", id), ("$actor", actor.ToString()), ("$admin", admin), ("$relay", relay),
                    ("$lead", access == MentorAccess.Lead), ("$mentor", access != MentorAccess.None));
            using var rows = cmd.ExecuteReader();
            return rows.Read() ? new Attachment(rows.GetString(0), rows.GetString(1), (byte[]) rows.GetValue(2)) : null;
        }
    }

    private Entry[] ReadEvents(string where, params (string, object?)[] parameters)
    {
        using var cmd = Command($"SELECT {EventColumns},{TicketColumns} FROM events e JOIN tickets t ON e.ticket=t.id WHERE {where}", parameters);
        using var rows = cmd.ExecuteReader();
        var entries = new List<Entry>();
        while (rows.Read()) entries.Add(Event(rows));
        return entries.ToArray();
    }

    public Entry[] Pending(long now, bool includeMentor = true)
    {
        lock (_lock)
            return ReadEvents("""
                t.archived=0 AND ($includeMentor OR t.mentor=0) AND NOT EXISTS(SELECT 1 FROM relay_delivery d WHERE d.event=e.id AND (d.done=1 OR d.retry>$now))
                AND NOT EXISTS(
                    SELECT 1 FROM events prior LEFT JOIN relay_delivery delivery ON delivery.event=prior.id
                    WHERE prior.ticket=e.ticket AND prior.id<e.id AND COALESCE(delivery.done,0)=0)
                AND (e.kind NOT IN ('closing','finished') OR NOT EXISTS(
                    SELECT 1 FROM relay_media media JOIN events prior ON prior.id=media.event
                    WHERE prior.ticket=e.ticket AND prior.id<e.id))
                ORDER BY e.id LIMIT 20
                """, ("$includeMentor", includeMentor), ("$now", now));
    }

    public Entry[] PendingMedia(long now, bool includeMentor = true)
    {
        lock (_lock)
            return ReadEvents("""
                t.archived=0 AND ($includeMentor OR t.mentor=0) AND e.id IN (SELECT event FROM relay_media WHERE retry<=$now) AND e.mime!=$loading
                ORDER BY e.id LIMIT 20
                """, ("$includeMentor", includeMentor), ("$now", now), ("$loading", AhelpLimits.Loading));
    }

    public bool QueueMedia(long id) => Write(() =>
    {
        var added = Execute("""
            INSERT OR IGNORE INTO relay_media(event)
            SELECT e.id FROM events e JOIN tickets t ON t.id=e.ticket WHERE e.id=$id AND t.archived=0 AND e.file IS NOT NULL
            AND e.kind IN ('created','message') AND e.origin NOT LIKE 'discord:%'
            AND NOT EXISTS(SELECT 1 FROM relay_delivery d WHERE d.event=e.id AND d.done=1)
            """, ("$id", id)) > 0;
        if (added)
            Ack(id, true, 0);
        return added;
    });

    public void AckMedia(long id, bool done, long retry)
    {
        lock (_lock)
        {
            if (done)
                Execute("DELETE FROM relay_media WHERE event=$id", ("$id", id));
            else
                Execute("UPDATE relay_media SET retry=$retry WHERE event=$id", ("$id", id), ("$retry", retry));
        }
    }

    public void Ack(long id, bool done, long retry)
    {
        lock (_lock)
            Execute("""
                INSERT INTO relay_delivery SELECT id,$done,$retry FROM events WHERE id=$id
                ON CONFLICT(event) DO UPDATE SET done=MAX(done,excluded.done),retry=excluded.retry
                """, ("$id", id), ("$done", done), ("$retry", retry));
    }

    public Entry[] Rewards()
    {
        lock (_lock)
        {
            var entries = ReadEvents("""
                e.kind='finished' AND t.status=3 AND e.rewarded=0 AND (t.mentor=0 OR EXISTS
                    (SELECT 1 FROM mentor_work w WHERE w.ticket=t.id AND w.mentor=t.assignee AND COALESCE(w.approved_by,w.player)=e.author))
                ORDER BY e.id LIMIT 10
                """).ToList();
            using var command = Command("SELECT event,ticket,number,author FROM pending_rewards ORDER BY event LIMIT 10");
            using var reader = command.ExecuteReader();
            while (reader.Read())
                entries.Add(new Entry(reader.GetInt64(0), new AhelpTicket(Guid.Parse(reader.GetString(1)), reader.GetInt64(2),
                    Guid.Empty, "", null, null, AhelpStatus.Resolved, 0), "finished",
                    new AhelpLine(reader.GetInt64(0), Guid.Parse(reader.GetString(3)), "", "", false, 0), ""));
            return entries.ToArray();
        }
    }

    public Entry[] History(long number, long before)
    {
        lock (_lock)
            return ReadEvents("t.number=$number AND ($before=0 OR e.id<$before) ORDER BY e.id DESC LIMIT 30",
                ("$number", number), ("$before", before));
    }

    public void MarkReward(long id)
    {
        lock (_lock)
        {
            Execute("UPDATE events SET rewarded=1 WHERE id=$id", ("$id", id));
            Execute("DELETE FROM pending_rewards WHERE event=$id", ("$id", id));
        }
    }

    public Entry[] Results(Guid player)
    {
        lock (_lock)
            return ReadEvents("""
                t.archived=0 AND t.player=$player AND e.kind='finished' AND e.id>COALESCE(
                (SELECT seen FROM reads WHERE ticket=t.id AND reader=$player),0)
                ORDER BY e.id LIMIT 20
                """, ("$player", player.ToString()));
    }

    public void MarkResult(Entry entry)
    {
        lock (_lock)
            Execute("""
                INSERT INTO reads VALUES ($ticket,$player,$seen)
                ON CONFLICT(ticket,reader) DO UPDATE SET seen=MAX(seen,excluded.seen)
                """, ("$ticket", entry.Ticket.Id.ToString()), ("$player", entry.Ticket.Player.ToString()), ("$seen", entry.Id));
    }

    public void Dispose()
    {
        lock (_lock) _connection.Dispose();
    }
}
