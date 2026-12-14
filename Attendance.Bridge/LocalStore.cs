using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Attendance.Bridge;

public sealed record StoredPunch(long Id, string Pin, DateTime Time);

/// <summary>A saved record of a blocked user. <see cref="User"/> is the user record itself; fingerprints and faces are not read out here.</summary>
public sealed record SavedRecord(long Id, string Kind, string? User);

/// <summary>How a command for the machine stands: answered (with the machine's code) or still waiting.</summary>
public sealed record CommandState(long Id, bool Done, int? Return, DateTime? FirstGivenAt);

/// <summary>
/// The bridge's own small database (App_Data\bridge.db): every punch and user the machine sent, whether it has
/// reached the website yet, the commands for the machine, and a few status values. Punches are kept here first, so
/// nothing is lost while the internet is down. It also holds who is blocked on the machine and, for them only,
/// the fingerprint and face records the machine gave before they were removed (see <see cref="MachineBlocking"/>).
/// </summary>
public sealed class LocalStore
{
    /// <summary>Sent punches are kept this long (to answer repeats from the machine), then deleted.</summary>
    public static readonly TimeSpan KeepSent = TimeSpan.FromDays(120);

    /// <summary>A command the machine took but did not answer is given again after this long.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(2);

    /// <summary>The machine takes several commands in one answer, one per line.</summary>
    public const int MaxCommandsAtOnce = 4;

    /// <summary>After the first command, more are added to one answer only up to about this many characters.</summary>
    public const int MaxCommandChars = 20_000;

    /// <summary>The "return code" of a command the machine never answered, or that could not be given.</summary>
    public const int NoAnswer = -9999;

    /// <summary>At most this many saved records per blocked user (a user has ten fingers, a face, a photo…).</summary>
    public const int MaxRecordsPerUser = 60;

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
            CREATE TABLE IF NOT EXISTS blocks (pin TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS biometrics (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                pin TEXT NOT NULL,
                kind TEXT NOT NULL,
                slot TEXT NOT NULL,
                data TEXT NOT NULL,
                saved_at TEXT NOT NULL,
                UNIQUE (pin, kind, slot));
            """)).GetAwaiter().GetResult();
        // Added later: a bridge.db made by an older version gets them now.
        Run(c =>
        {
            AddColumn(c, "commands", "first_given_at", "TEXT NULL");
            AddColumn(c, "commands", "biometric_id", "INTEGER NULL");
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
    }

    private static void AddColumn(SqliteConnection connection, string table, string column, string type)
    {
        using var has = connection.CreateCommand();
        has.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (Convert.ToInt32(has.ExecuteScalar()) == 0)
            Execute(connection, $"ALTER TABLE {table} ADD COLUMN {column} {type}");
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

    /// <summary>
    /// Queues a command and returns its number. With <paramref name="biometricId"/> the command writes that saved
    /// record back: its text is made when it is given, so a fingerprint is never copied into the command list.
    /// </summary>
    public Task<long> QueueCommandAsync(string text, DateTime now, long? biometricId = null) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "INSERT INTO commands (text, queued_at, biometric_id) VALUES ($text, $now, $biometric); SELECT last_insert_rowid()";
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$now", Text(now));
        command.Parameters.AddWithValue("$biometric", (object?)biometricId ?? DBNull.Value);
        return Task.FromResult(Convert.ToInt64(command.ExecuteScalar()));
    });

    /// <summary>
    /// The next commands for the machine as "C:id:text", one per line (at most <see cref="MaxCommandsAtOnce"/>),
    /// or "OK" when there is none.
    /// </summary>
    public Task<string> NextCommandAsync(DateTime now) => Run(c =>
    {
        var waiting = new List<(long Id, string Text, bool Record, string? Kind, string? Data)>();
        using (var command = c.CreateCommand())
        {
            command.CommandText = """
                SELECT c.id, c.text, c.biometric_id, b.kind, b.data FROM commands c
                LEFT JOIN biometrics b ON b.id = c.biometric_id
                WHERE c.done_at IS NULL AND (c.given_at IS NULL OR c.given_at < $resend)
                ORDER BY c.id LIMIT $take
                """;
            command.Parameters.AddWithValue("$resend", Text(now - ResendAfter));
            command.Parameters.AddWithValue("$take", MaxCommandsAtOnce);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                waiting.Add((reader.GetInt64(0), reader.GetString(1), !reader.IsDBNull(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }

        using var transaction = c.BeginTransaction();
        using var given = c.CreateCommand();
        given.Transaction = transaction;
        given.CommandText = "UPDATE commands SET given_at = $now, first_given_at = COALESCE(first_given_at, $now) WHERE id = $id";
        given.Parameters.AddWithValue("$now", Text(now));
        var givenId = given.Parameters.Add("$id", SqliteType.Integer);
        using var gone = c.CreateCommand();
        gone.Transaction = transaction;
        gone.CommandText = "UPDATE commands SET done_at = $now, return_code = $code WHERE id = $id";
        gone.Parameters.AddWithValue("$now", Text(now));
        gone.Parameters.AddWithValue("$code", NoAnswer);
        var goneId = gone.Parameters.Add("$id", SqliteType.Integer);

        var lines = new List<string>();
        var chars = 0;
        foreach (var (id, text, record, kind, data) in waiting)
        {
            if (record && (kind is null || data is null))
            {
                // The saved record it was to write back is gone: nothing to give.
                goneId.Value = id;
                gone.ExecuteNonQuery();
                continue;
            }
            var line = $"C:{id}:{(record ? MachineProtocol.RestoreCommand(kind!, data!) : text)}";
            if (lines.Count > 0 && chars + line.Length > MaxCommandChars)
                break;
            lines.Add(line);
            chars += line.Length;
            givenId.Value = id;
            given.ExecuteNonQuery();
        }
        transaction.Commit();
        return Task.FromResult(lines.Count == 0 ? "OK" : string.Join('\n', lines));
    });

    /// <summary>How the given commands stand. One that is not in the list any more counts as never answered.</summary>
    public Task<List<CommandState>> GetCommandStatesAsync(IReadOnlyCollection<long> ids) => Run(c =>
    {
        var states = new List<CommandState>();
        using var command = c.CreateCommand();
        command.CommandText = "SELECT done_at IS NOT NULL, return_code, first_given_at FROM commands WHERE id = $id";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        foreach (var commandId in ids)
        {
            id.Value = commandId;
            using var reader = command.ExecuteReader();
            states.Add(!reader.Read()
                ? new CommandState(commandId, true, NoAnswer, null)
                : new CommandState(commandId, reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    reader.IsDBNull(2) ? null : ParseTime(reader.GetString(2))));
        }
        return Task.FromResult(states);
    });

    /// <summary>Commands the machine never answered are given up (it does not know them).</summary>
    public Task GiveUpCommandsAsync(IReadOnlyCollection<long> ids, DateTime now) =>
        CommandsDoneAsync(ids.Select(id => (id, NoAnswer)), now);

    public Task CommandsDoneAsync(IEnumerable<(long Id, int Return)> answers, DateTime now) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "UPDATE commands SET done_at = $now, return_code = $code WHERE id = $id AND done_at IS NULL";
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

    // ---------- People blocked on the machine, and what the machine gave about them ----------

    public Task<string?> GetUserNameAsync(string pin) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT name FROM users WHERE pin = $pin";
        command.Parameters.AddWithValue("$pin", pin);
        return Task.FromResult(command.ExecuteScalar() as string);
    });

    /// <summary>Everyone being blocked, blocked or just put back: machine user number → how it stands.</summary>
    public Task<Dictionary<string, MachineBlock>> GetBlocksAsync() => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT pin, json FROM blocks ORDER BY pin";
        using var reader = command.ExecuteReader();
        var blocks = new Dictionary<string, MachineBlock>();
        while (reader.Read())
            if (System.Text.Json.JsonSerializer.Deserialize<MachineBlock>(reader.GetString(1)) is { } block)
                blocks[reader.GetString(0)] = block;
        return Task.FromResult(blocks);
    });

    public Task SaveBlockAsync(string pin, MachineBlock block) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "INSERT INTO blocks (pin, json) VALUES ($pin, $json) ON CONFLICT (pin) DO UPDATE SET json = excluded.json";
        command.Parameters.AddWithValue("$pin", pin);
        command.Parameters.AddWithValue("$json", System.Text.Json.JsonSerializer.Serialize(block));
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    });

    public Task RemoveBlockAsync(string pin) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "DELETE FROM blocks WHERE pin = $pin";
        command.Parameters.AddWithValue("$pin", pin);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    });

    /// <summary>Keeps records the machine sent (a newer copy of the same finger replaces the older one). Returns how many were kept.</summary>
    public Task<int> SaveRecordsAsync(IEnumerable<MachineRecord> records, DateTime now) => Run(c =>
    {
        using var transaction = c.BeginTransaction();
        using var count = c.CreateCommand();
        count.Transaction = transaction;
        count.CommandText = """
            SELECT (SELECT COUNT(*) FROM biometrics WHERE pin = $pin),
                   (SELECT COUNT(*) FROM biometrics WHERE pin = $pin AND kind = $kind AND slot = $slot)
            """;
        using var save = c.CreateCommand();
        save.Transaction = transaction;
        save.CommandText = """
            INSERT INTO biometrics (pin, kind, slot, data, saved_at) VALUES ($pin, $kind, $slot, $data, $now)
            ON CONFLICT (pin, kind, slot) DO UPDATE SET data = excluded.data, saved_at = excluded.saved_at
            """;
        var parameters = new[] { count, save }.Select(command => (
            Pin: command.Parameters.Add("$pin", SqliteType.Text),
            Kind: command.Parameters.Add("$kind", SqliteType.Text),
            Slot: command.Parameters.Add("$slot", SqliteType.Text))).ToList();
        var data = save.Parameters.Add("$data", SqliteType.Text);
        save.Parameters.AddWithValue("$now", Text(now));
        var kept = 0;
        foreach (var record in records)
        {
            foreach (var p in parameters)
                (p.Pin.Value, p.Kind.Value, p.Slot.Value) = (record.Pin, record.Kind, record.Slot);
            using (var reader = count.ExecuteReader())
            {
                reader.Read();
                if (reader.GetInt32(1) == 0 && reader.GetInt32(0) >= MaxRecordsPerUser)
                    continue;
            }
            data.Value = record.Data;
            save.ExecuteNonQuery();
            kept++;
        }
        transaction.Commit();
        return Task.FromResult(kept);
    });

    /// <summary>What is saved about a user, oldest first. Only the user record itself is read out.</summary>
    public Task<List<SavedRecord>> GetSavedRecordsAsync(string pin) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "SELECT id, kind, CASE WHEN kind = $user THEN data END FROM biometrics WHERE pin = $pin ORDER BY id";
        command.Parameters.AddWithValue("$user", MachineProtocol.UserKind);
        command.Parameters.AddWithValue("$pin", pin);
        using var reader = command.ExecuteReader();
        var list = new List<SavedRecord>();
        while (reader.Read())
            list.Add(new SavedRecord(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        return Task.FromResult(list);
    });

    public Task DeleteSavedRecordsAsync(string pin) => Run(c =>
    {
        using var command = c.CreateCommand();
        command.CommandText = "DELETE FROM biometrics WHERE pin = $pin";
        command.Parameters.AddWithValue("$pin", pin);
        command.ExecuteNonQuery();
        return Task.CompletedTask;
    });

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
