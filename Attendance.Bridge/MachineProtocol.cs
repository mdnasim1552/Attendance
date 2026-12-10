using System.Globalization;

namespace Attendance.Bridge;

public sealed record MachinePunch(string Pin, DateTime Time);

public sealed record MachineUser(string Pin, string? Name);

/// <summary>
/// The text a ZKTeco / eSSL machine sends in "push" (ADMS, Cloud Server) mode, and what it is answered.
/// <list type="bullet">
/// <item>GET /iclock/cdata?SN=…: asks for its settings when it starts (<see cref="Options"/>);</item>
/// <item>POST /iclock/cdata?SN=…&amp;table=ATTLOG: punches, "PIN	yyyy-MM-dd HH:mm:ss	…" one per line;</item>
/// <item>POST /iclock/cdata?SN=…&amp;table=OPERLOG or USERINFO: users, "USER PIN=…	Name=…" lines;</item>
/// <item>GET /iclock/getrequest?SN=…: asks for a command ("C:id:text", or "OK" for none);</item>
/// <item>POST /iclock/devicecmd?SN=…: answers a command, "ID=…&amp;Return=…&amp;CMD=…".</item>
/// </list>
/// </summary>
public static class MachineProtocol
{
    /// <summary>Asks the machine for every user (name and number).</summary>
    public const string GetUsersCommand = "DATA QUERY USERINFO";

    /// <summary>Asks the machine to send again the punches it stored in a period.</summary>
    public static string GetPunchesCommand(DateTime from, DateTime to) =>
        $"DATA QUERY ATTLOG StartTime={from.Date:yyyy-MM-dd} 00:00:00\tEndTime={to.Date:yyyy-MM-dd} 23:59:59";

    /// <summary>
    /// Settings sent to the machine when it starts: send new punches at once (Realtime), ask for commands every
    /// 10 seconds, and send the punches still in its memory (ATTLOGStamp=None) the first time.
    /// </summary>
    public static string Options(string serial) =>
        $"GET OPTION FROM: {serial}\r\n" +
        "ATTLOGStamp=None\r\n" +
        "OPERLOGStamp=9999\r\n" +
        "ATTPHOTOStamp=9999\r\n" +
        "ErrorDelay=30\r\n" +
        "Delay=10\r\n" +
        "TransTimes=00:00;14:05\r\n" +
        "TransInterval=1\r\n" +
        "TransFlag=TransData AttLog\tOpLog\tEnrollUser\r\n" +
        "Realtime=1\r\n" +
        "Encrypt=None\r\n";

    /// <summary>ATTLOG lines: "PIN	2026-12-10 09:01:22	status	verify…". Bad lines are skipped.</summary>
    public static List<MachinePunch> ParseAttLog(string body)
    {
        var punches = new List<MachinePunch>();
        foreach (var raw in body.Split('\n'))
        {
            var fields = raw.Trim('\r', ' ', '\0').Split('\t');
            if (fields.Length < 2)
                continue;
            var pin = fields[0].Trim();
            if (pin.Length is 0 or > 20 || !TryTime(fields[1], out var time))
                continue;
            punches.Add(new MachinePunch(pin, time));
        }
        return punches;
    }

    /// <summary>
    /// Punches as newer firmware answers a query, a table at a time: "transaction pin=1	time=2026-12-09 07:15:02	…"
    /// (also "checktime=" / "attTime=").
    /// </summary>
    public static List<MachinePunch> ParseQueryPunches(string body)
    {
        var punches = new List<MachinePunch>();
        foreach (var fields in KeyValueLines(body))
        {
            if (!fields.TryGetValue("pin", out var pin) || pin.Length is 0 or > 20)
                continue;
            var text = fields.GetValueOrDefault("time") ?? fields.GetValueOrDefault("checktime") ?? fields.GetValueOrDefault("attTime");
            if (text is not null && TryTime(text, out var time))
                punches.Add(new MachinePunch(pin, time));
        }
        return punches;
    }

    /// <summary>
    /// Users: "USER PIN=12	Name=Rifat Hasan	Pri=0…" (cdata) or "user uid=1	pin=12	name=…" (querydata).
    /// Fingerprint, face and photo lines are ignored and never kept.
    /// </summary>
    public static List<MachineUser> ParseUsers(string body)
    {
        var users = new List<MachineUser>();
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim('\r', ' ', '\0');
            if (line.StartsWith("USER ", StringComparison.OrdinalIgnoreCase))
                line = line[5..];
            else if (!line.StartsWith("PIN=", StringComparison.OrdinalIgnoreCase) && !line.StartsWith("uid=", StringComparison.OrdinalIgnoreCase))
                continue;
            var fields = Fields(line);
            if (!fields.TryGetValue("PIN", out var pin) || pin.Length is 0 or > 20)
                continue;
            var name = fields.GetValueOrDefault("Name")?.Trim();
            users.Add(new MachineUser(pin, string.IsNullOrEmpty(name) ? null : name.Length > 100 ? name[..100] : name));
        }
        return users;
    }

    /// <summary>Asks the machine what it holds; it answers with lines like "UserCount=21" and "TransactionCount=5".</summary>
    public const string InfoCommand = "INFO";

    /// <summary>
    /// "INFO=Ver 8.0.4.2,21,0,5,192.168.0.201,…" on getrequest: firmware, users, fingerprints, attendance records, IP…
    /// </summary>
    public static (int? Users, int? Records)? ParseInfoQuery(string? info)
    {
        var parts = info?.Split(',');
        if (parts is not { Length: >= 4 })
            return null;
        int? Number(string text) => int.TryParse(text.Trim(), out var n) && n >= 0 ? n : null;
        var counts = (Number(parts[1]), Number(parts[3]));
        return counts is (null, null) ? null : counts;
    }

    /// <summary>The answer to <see cref="InfoCommand"/>: "UserCount=21", "TransactionCount=5" (or "AttLogCount=5").</summary>
    public static (int? Users, int? Records)? ParseInfoAnswer(string body)
    {
        var fields = body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimStart('~').Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);
        int? Number(params string[] keys) =>
            keys.Select(k => fields.GetValueOrDefault(k)).FirstOrDefault(v => v is not null) is { } text && int.TryParse(text, out var n) ? n : null;
        var counts = (Number("UserCount"), Number("TransactionCount", "AttLogCount", "AttCount"));
        return counts is (null, null) ? null : counts;
    }

    /// <summary>Command answers: "ID=3&amp;Return=0&amp;CMD=DATA" one per line → (id, return code).</summary>
    public static List<(long Id, int Return)> ParseCommandResults(string body)
    {
        var answers = new List<(long, int)>();
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split('&').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);
            if (fields.TryGetValue("ID", out var id) && long.TryParse(id, out var commandId))
                answers.Add((commandId, fields.TryGetValue("Return", out var r) && int.TryParse(r, out var code) ? code : 0));
        }
        return answers;
    }

    private static IEnumerable<Dictionary<string, string>> KeyValueLines(string body)
    {
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim('\r', ' ', '\0');
            var space = line.IndexOf(' ');
            if (space > 0 && !line[..space].Contains('='))
                line = line[(space + 1)..];
            yield return Fields(line);
        }
    }

    private static Dictionary<string, string> Fields(string line) =>
        line.Split('\t').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First()[1].Trim(), StringComparer.OrdinalIgnoreCase);

    private static bool TryTime(string text, out DateTime time) =>
        DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
