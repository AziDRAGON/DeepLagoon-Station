using Microsoft.Data.Sqlite;

namespace Content.Server._DeepLagoon.Economy;

internal sealed class TradeMallQuotaStore : IDisposable
{
    internal const int DailyLimit = 50;

    private readonly SqliteConnection _connection;

    public TradeMallQuotaStore(string path)
    {
#if USE_SYSTEM_SQLITE
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
#endif
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());

        try
        {
            _connection.Open();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS trade_mall_quota (
                    player TEXT PRIMARY KEY NOT NULL,
                    day INTEGER NOT NULL,
                    purchases INTEGER NOT NULL,
                    sales INTEGER NOT NULL
                );
                """;
            command.ExecuteNonQuery();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public static int MoscowDay(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(3)).DateTime).DayNumber;

    public bool TryReservePurchase(Guid player, int day)
    {
        using var command = Command(player, day, """
            INSERT INTO trade_mall_quota (player, day, purchases, sales)
            VALUES ($player, $day, 1, 0)
            ON CONFLICT(player) DO UPDATE SET
                day = $day,
                purchases = CASE WHEN day = $day THEN purchases + 1 ELSE 1 END,
                sales = CASE WHEN day = $day THEN sales ELSE 0 END
            WHERE day < $day OR (day = $day AND purchases < $limit)
            """);
        command.Parameters.AddWithValue("$limit", DailyLimit);
        return command.ExecuteNonQuery() == 1;
    }

    public void CancelPurchase(Guid player, int day)
    {
        using var command = Command(player, day, """
            UPDATE trade_mall_quota SET purchases = purchases - 1
            WHERE player = $player AND day = $day AND purchases > 0
            """);
        command.ExecuteNonQuery();
    }

    public long? RecordSale(Guid player, int day, bool crafted)
    {
        using var command = Command(player, day, """
            INSERT INTO trade_mall_quota (player, day, purchases, sales)
            VALUES ($player, $day, 0, 1)
            ON CONFLICT(player) DO UPDATE SET
                day = $day,
                purchases = CASE WHEN day = $day THEN purchases ELSE 0 END,
                sales = CASE WHEN day = $day THEN sales + 1 ELSE 1 END
            WHERE day < $day OR (day = $day AND (sales < $limit OR $crafted))
            RETURNING sales
            """);
        command.Parameters.AddWithValue("$limit", DailyLimit);
        command.Parameters.AddWithValue("$crafted", crafted);
        return (long?)command.ExecuteScalar();
    }

    private SqliteCommand Command(Guid player, int day, string sql)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$player", player);
        command.Parameters.AddWithValue("$day", day);
        return command;
    }

    public void Dispose() => _connection.Dispose();
}
