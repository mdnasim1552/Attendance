using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Attendance.Bridge;

public sealed record StoredPunch(long Id, string Pin, DateTime Time);

/// <summary>
/// The bridge's own small database (App_Data\bridge.db): every punch and user the machine sent, whether it has
/// reached the website yet, the commands for the machine, and a few status values. Punches are kept here first, so
/// nothing is lost while the internet is down.
/// </summary>
public sealed class LocalStore
{
    /// <summary>Sent punches are kept this long (to answer repeats from the machine), then deleted.</summary>
    public static readonly TimeSpan KeepSent = TimeSpan.FromDays(120);

    /// <summary>A command the machine took but did not answer is given again after this long.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(2);

    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    private readonly string _connectionString;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public LocalStore(string file)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = true }.ToString();
        Run(c => Execute(c, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS punches (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                pin TEXT NOT NULL,
                time TEXT NOT NULL,
                received_at TEXT NOT NULL,
                sent_at TEXT NULL,
                UNIQUE (pin, time));
            CREATE INDEX IF NOT EXISTS ix_punches_unsent ON punches (sent_at, id);
            CREATE TABLE IF NOT EXISTS users (
                pin TEXT PRIMARY KEY,
                name TEXT NULL,
                updated_at TEXT NOT NULL,
                sent INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS commands (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                text TEXT NOT NULL,
                queued_at TEXT NOT NULL,
                given_at TEXT NULL,
                done_at TEXT NULL,
                return_code INTEGER NULL);
            CREATE TABLE IF NOT EXISTS state (key TEXT PRIMARY KEY, value TEXT NULL);
            """)).GetAwaiter().GetResult();
    }

    // ---------- Punches ----------

    /// <summary>Keeps new punches (repeats are ignored). Returns how many were new.</summary>
    public Task<int> AddPunchesAsync(IEnumerable<MachinePunch> punches, DateTime now) => Run(c =>
    {
        using var transaction = c.BeginTransaction();
        using var command = c.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO punches (pin, time, received_at) VALUES ($pin, $time, $now)";
        var pin = command.Parameters.Add("$pin", SqliteType.Text);
        var time = command.Parameters.Add("$time", SqliteType.Text);
        command.Parameters.AddWithValue("$now", Text(now));
        var added = 0;
        foreach (var p in punches)
        {
            pin.Value = p.Pin;
            time.Value = Text(p.Time);
            added += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return Task.FromResult(added);
    });

    public Task<List<StoredPunch>> GetUnsentPunchesAsync(int take) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT id, pin, time FROM punches WHERE sent_at IS NULL ORDER BY id LIMIT $take";
        command.Parameters.AddWithValue("$take", take);
        using var reader = command.ExecuteReader();
        var list = new List<StoredPunch>();
        while (reader.Read())
            list.Add(new StoredPunch(reader.GetInt64(0), reader.GetString(1), ParseTime(reader.GetString(2))));
        return Task.FromResult(list);
    });

    public Task MarkPunchesSentAsync(IReadOnlyCollection<long> ids, DateTime now) => Run(c =>
    {
        using var transaction = c.BeginTransaction();
        using var command = c.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE punches SET sent_at = $now WHERE id = $id";
        command.Parameters.AddWithValue("$now", Text(now));
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        foreach (var value in ids)
        {
            id.Value = value;
            command.ExecuteNonQuery();
        }
        // Old sent punches are not needed any more.
        using var prune = c.CreateCommand();
        prune.Transaction = transaction;
        prune.CommandText = "DELETE FROM punches WHERE sent_at IS NOT NULL AND time < $before";
        prune.Parameters.AddWithValue("$before", Text(now - KeepSent));
        prune.ExecuteNonQuery();
        transaction.Commit();
        return Task.CompletedTask;
    });

    public Task<int> CountUnsentPunchesAsync() => Run(c => Task.FromResult(Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM punches WHERE sent_at IS NULL"))));

    // ---------- Users ----------

    /// <summary>Keeps the machine's users; new users and changed names are marked to send. Returns how many changed.</summary>
    public Task<int> UpsertUsersAsync(IEnumerable<MachineUser> users, DateTime now) => Run(c =>
    {
        using var transaction = c.BeginTransaction();
        using var command = c.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO users (pin, name, updated_at, sent) VALUES ($pin, $name, $now, 0)
            ON CONFLICT (pin) DO UPDATE SET name = excluded.name, updated_at = excluded.updated_at, sent = 0
            WHERE users.name IS NOT excluded.name
            """;
        var pin = command.Parameters.Add("$pin", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        command.Parameters.AddWithValue("$now", Text(now));
        var changed = 0;
        foreach (var user in users.DistinctBy(u => u.Pin))
        {
            pin.Value = user.Pin;
            name.Value = (object?)user.Name ?? DBNull.Value;
            changed += command.ExecuteNonQuery();
        }
        transaction.Commit();
        return Task.FromResult(changed);
    });

    /// <summary>After "Get users" on the website: every user is sent again, changed or not.</summary>
    public Task ResendAllUsersAsync() => Run(c => Execute(c, "UPDATE users SET sent = 0"));

    public Task<List<MachineUser>> GetUnsentUsersAsync() => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT pin, name FROM users WHERE sent = 0 ORDER BY pin";
        using var reader = command.ExecuteReader();
        var list = new List<MachineUser>();
        while (reader.Read())
            list.Add(new MachineUser(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return Task.FromResult(list);
    });

    public Task MarkUsersSentAsync(IEnumerable<MachineUser> users) => Run(c =>
    {
        using var transaction = c.BeginTransaction();
        using var command = c.CreateCommand();
        command.Transaction = transaction;
        // Only if the name is still the one sent (it may have changed meanwhile).
        command.CommandText = "UPDATE users SET sent = 1 WHERE pin = $pin AND name IS $name";
        var pin = command.Parameters.Add("$pin", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        foreach (var user in users)
        {
            pin.Value = user.Pin;
            name.Value = (object?)user.Name ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return Task.CompletedTask;
    });

    // ---------- Commands for the machine ----------

    public Task QueueCommandAsync(string text, DateTime now) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "INSERT INTO commands (text, queued_at) VALUES ($text, $now)";
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$now", Text(now));
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    });

    /// <summary>The next command for the machine as "C:id:text", or "OK" when there is none.</summary>
    public Task<string> NextCommandAsync(DateTime now) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = """
            SELECT id, text FROM commands
            WHERE done_at IS NULL AND (given_at IS NULL OR given_at < $resend)
            ORDER BY id LIMIT 1
            """;
        command.Parameters.AddWithValue("$resend", Text(now - ResendAfter));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return Task.FromResult("OK");
        var (id, text) = (reader.GetInt64(0), reader.GetString(1));
        reader.Close();
        using var given = c.CreateCommand();
        given.CommandText = "UPDATE commands SET given_at = $now WHERE id = $id";
        given.Parameters.AddWithValue("$now", Text(now));
        given.Parameters.AddWithValue("$id", id);
        given.ExecuteNonQuery();
        return Task.FromResult($"C:{id}:{text}");
    });

    public Task CommandsDoneAsync(IEnumerable<(long Id, int Return)> answers, DateTime now) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "UPDATE commands SET done_at = $now, return_code = $code WHERE id = $id";
        command.Parameters.AddWithValue("$now", Text(now));
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var code = command.Parameters.Add("$code", SqliteType.Integer);
        foreach (var (commandId, returnCode) in answers)
        {
            id.Value = commandId;
            code.Value = returnCode;
            command.ExecuteNonQuery();
        }
        return Task.CompletedTask;
    });

    public Task<int> CountWaitingCommandsAsync() => Run(c => Task.FromResult(Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM commands WHERE done_at IS NULL"))));

    // ---------- Status values ----------

    public Task SetAsync(string key, string? value) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "INSERT INTO state (key, value) VALUES ($key, $value) ON CONFLICT (key) DO UPDATE SET value = excluded.value";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    });

    public Task<string?> GetAsync(string key) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT value FROM state WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return Task.FromResult(command.ExecuteScalar() as string);
    });

    public static string Text(DateTime time) => time.ToString(TimeFormat, CultureInfo.InvariantCulture);

    public static DateTime ParseTime(string text) => DateTime.ParseExact(text, TimeFormat, CultureInfo.InvariantCulture);

    // ---------- Helpers ----------

    /// <summary>One operation at a time, each on its own connection (the machine and the sender work in parallel).</summary>
    private async Task<T> Run<T>(Func<SqliteConnection, Task<T>> work)
    {
        await _lock.WaitAsync();
        try
        {
            await using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            return await work(connection);
        }
        finally
        {
            _lock.Release();
        }
    }

    private Task Run(Func<SqliteConnection, Task> work) => Run(async c =>
    {
        await work(c);
        return true;
    });

    private static Task Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
