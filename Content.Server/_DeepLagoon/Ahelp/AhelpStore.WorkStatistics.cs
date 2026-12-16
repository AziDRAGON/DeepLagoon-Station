using Content.Shared._DeepLagoon.Ahelp;

namespace Content.Server._DeepLagoon.Ahelp;

public sealed partial class AhelpStore
{
    public static readonly long WorkStatisticsStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(3)).ToUnixTimeSeconds();
    public sealed record WorkCompletion(Guid Ticket, Guid Author, int Outcome, long At);
    public sealed record WorkCount(Guid Author, long Resolved, long Rejected);
    public sealed record WorkStatistics(long TrackingSince, WorkCount[] Counts);

    private void InitializeWorkStatistics()
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS ahelp_work(
                ticket TEXT PRIMARY KEY, author TEXT NOT NULL, outcome INTEGER NOT NULL CHECK(outcome IN (3,4)),
                completed INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS ahelp_work_period ON ahelp_work(completed,author,outcome);
            INSERT OR IGNORE INTO ahelp_state(name,value) VALUES('work_tracking_since',$now);
            INSERT OR IGNORE INTO ahelp_work(ticket,author,outcome,completed)
            SELECT t.id,t.assignee,t.outcome,MIN(e.created) FROM tickets t JOIN events e ON e.ticket=t.id
            WHERE t.mentor=0 AND t.outcome IN (3,4) AND t.assignee IS NOT NULL AND t.assignee<>t.player
                AND t.assignee<>'00000000-0000-0000-0000-000000000000'
                AND e.author=t.assignee AND e.kind IN ('closing','finished')
            GROUP BY t.id HAVING MIN(e.created)>=$start;
            """, ("$now", Math.Max(WorkStatisticsStart, DateTimeOffset.UtcNow.ToUnixTimeSeconds())), ("$start", WorkStatisticsStart));
    }

    private void InsertWork(WorkCompletion item)
    {
        if (item.Ticket == Guid.Empty || item.Author == Guid.Empty || item.At < WorkStatisticsStart ||
            item.Outcome != (int) AhelpStatus.Resolved && item.Outcome != (int) AhelpStatus.Rejected)
            throw new ArgumentException("Invalid ahelp work completion.");
        using var prior = Command("SELECT author,outcome,completed FROM ahelp_work WHERE ticket=$ticket", ("$ticket", item.Ticket.ToString()));
        using (var row = prior.ExecuteReader())
            if (row.Read())
            {
                if (Guid.Parse(row.GetString(0)) != item.Author || row.GetInt32(1) != item.Outcome || row.GetInt64(2) != item.At)
                    throw new InvalidOperationException("Conflicting ahelp work history.");
                return;
            }
        Execute("INSERT INTO ahelp_work(ticket,author,outcome,completed) VALUES($ticket,$author,$outcome,$at)",
            ("$ticket", item.Ticket.ToString()), ("$author", item.Author.ToString()), ("$outcome", item.Outcome), ("$at", item.At));
    }

    /// <summary>Import only verified terminal decisions. Replaying a snapshot never counts a ticket twice.</summary>
    public void ImportWork(IEnumerable<WorkCompletion> items) => Write(() =>
    {
        foreach (var item in items) InsertWork(item);
        return true;
    });

    public WorkStatistics ReadWorkStatistics(long start, long end)
    {
        if (start < 0 || end <= start || end > 253402300800 || end - start > 370L * 86400)
            throw new ArgumentException("Invalid ahelp statistics period.");
        lock (_lock)
        {
            using var coverage = Command("SELECT value FROM ahelp_state WHERE name='work_tracking_since'");
            var tracking = long.Parse((string) coverage.ExecuteScalar()!, System.Globalization.CultureInfo.InvariantCulture);
            using var query = Command("""
                SELECT author,SUM(outcome=3),SUM(outcome=4) FROM ahelp_work
                WHERE completed >= $start AND completed < $end GROUP BY author ORDER BY author
                """, ("$start", Math.Max(start, WorkStatisticsStart)), ("$end", end));
            using var rows = query.ExecuteReader();
            var counts = new List<WorkCount>();
            while (rows.Read()) counts.Add(new(Guid.Parse(rows.GetString(0)), rows.GetInt64(1), rows.GetInt64(2)));
            return new(tracking, counts.ToArray());
        }
    }
}
