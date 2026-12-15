namespace Attendance.Bridge;

/// <summary>The "Bridge" section of appsettings.json.</summary>
public sealed class BridgeOptions
{
    /// <summary>The Attendance website, e.g. https://attendance.myoffice.com</summary>
    public string? ServerUrl { get; set; }

    /// <summary>From the website: Settings › Make a key.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The port the machine sends to (Cloud Server setting on the machine: this PC's address and this port).</summary>
    public int Port { get; set; } = 8085;

    /// <summary>Optional: only this machine is answered (its serial number). Empty: any machine on the office network.</summary>
    public string? MachineSerial { get; set; }

    /// <summary>How often new punches and users are sent to the website.</summary>
    public int SendEverySeconds { get; set; } = 10;

    /// <summary>How often the bridge reports its status (and picks up "Ask the machine" requests).</summary>
    public int StatusEverySeconds { get; set; } = 30;

    /// <summary>A problem with these settings, or null.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(ServerUrl) || string.IsNullOrWhiteSpace(ApiKey))
            return "Set ServerUrl and ApiKey in appsettings.json (Bridge section), then restart the service.";
        if (!Uri.TryCreate(ServerUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return "ServerUrl must be the website's address, like https://attendance.myoffice.com";
        return null;
    }

    /// <summary>
    /// Something that works but is not safe, or null. The website may be http or https; over http (other than this
    /// PC itself) the key and the punches cross the internet unprotected.
    /// </summary>
    public string? Warning() =>
        Uri.TryCreate(ServerUrl?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == "http" && !uri.IsLoopback
            ? "ServerUrl is http://, so the key and the punches travel unprotected. Use https:// when the website has it."
            : null;
}

/// <summary>Keys of the bridge's status values (LocalStore state table).</summary>
public static class StateKeys
{
    public const string MachineSerial = "machine-serial";
    public const string MachineLastContact = "machine-last-contact";
    public const string MachinePushVersion = "machine-push-version";
    public const string LastSentAt = "last-sent-at";
    public const string LastError = "last-error";
    public const string MachineUsers = "machine-users";
    public const string MachineRecords = "machine-records";
    public const string MachineInfoAt = "machine-info-at";
}
