using System.Net;
using System.Text;
using System.Text.Json;
using Attendance.Bridge;

namespace Attendance.Tests;

/// <summary>The Attendance Bridge (the Windows service on the office PC): the machine's text, its store, and sending.</summary>
public sealed class BridgeServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 10, 10, 0, 0);
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"bridge-test-{Guid.NewGuid():N}.db");
    private readonly LocalStore _store;
    private readonly BridgeOptions _options = new() { ServerUrl = "https://attendance.example.com/", ApiKey = "att_secret" };

    public BridgeServiceTests() => _store = new LocalStore(_file);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" })
            File.Delete(f);
    }

    [Fact]
    public void Reads_the_machines_text()
    {
        Assert.Equal([new MachinePunch("3", new DateTime(2026, 12, 10, 8, 5, 15)), new MachinePunch("12", new DateTime(2026, 12, 10, 9, 0, 0))],
            MachineProtocol.ParseAttLog("3\t2026-12-10 08:05:15\t0\t15\t0\t0\r\n12\t2026-12-10 09:00:00\t1\n\nbad line\n4\tnot a time\n"));

        Assert.Equal([new MachineUser("3", "Rifat.Hasan"), new MachineUser("12", null), new MachineUser("7", "Kamrul")],
            MachineProtocol.ParseUsers("USER PIN=3\tName=Rifat.Hasan\tPri=0\nFP PIN=3\tFID=1\tTMP=AAAA\nUSER PIN=12\tName=\nuser uid=4\tpin=7\tname=Kamrul\n"));

        Assert.Equal([new MachinePunch("7", new DateTime(2026, 12, 1, 7, 15, 2))],
            MachineProtocol.ParseQueryPunches("transaction cardno=\tpin=7\tverified=1\ttime=2026-12-01 07:15:02\n"));

        Assert.Equal([(5L, 0), (6L, -1)], MachineProtocol.ParseCommandResults("ID=5&Return=0&CMD=DATA\nID=6&Return=-1&CMD=DATA"));
        Assert.Equal("DATA QUERY ATTLOG StartTime=2026-11-10 00:00:00\tEndTime=2026-12-10 23:59:59",
            MachineProtocol.GetPunchesCommand(new DateTime(2026, 11, 10, 15, 0, 0), new DateTime(2026, 12, 10)));
    }

    [Fact]
    public async Task Keeps_punches_once_and_gives_commands_until_answered()
    {
        Assert.Equal(2, await _store.AddPunchesAsync([new("1", Now), new("1", Now.AddHours(1))], Now));
        Assert.Equal(1, await _store.AddPunchesAsync([new("1", Now), new("2", Now)], Now));   // a repeat is ignored
        Assert.Equal(3, await _store.CountUnsentPunchesAsync());

        Assert.Equal("OK", await _store.NextCommandAsync(Now));
        await _store.QueueCommandAsync(MachineProtocol.GetUsersCommand, Now);
        var command = await _store.NextCommandAsync(Now);
        Assert.Equal("C:1:DATA QUERY USERINFO", command);
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddSeconds(30)));               // given, waiting for the answer
        Assert.Equal(command, await _store.NextCommandAsync(Now.AddMinutes(3)));             // no answer: given again
        await _store.CommandsDoneAsync([(1, 0)], Now.AddMinutes(3));
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddMinutes(10)));
    }

    [Fact]
    public async Task Sends_users_and_punches_and_keeps_them_while_offline()
    {
        await _store.UpsertUsersAsync([new("3", "Rifat.Hasan"), new("4", "Rony")], Now);
        await _store.AddPunchesAsync([new("3", Now.AddHours(-2)), new("4", Now.AddHours(-1))], Now);
        var website = new FakeWebsite { Down = true };

        await Assert.ThrowsAsync<HttpRequestException>(() => Forwarder.SendAsync(_store, _options, website.Client, Now));
        Assert.Equal(2, await _store.CountUnsentPunchesAsync());                              // nothing lost

        website.Down = false;
        Assert.Equal(2, await Forwarder.SendAsync(_store, _options, website.Client, Now));
        Assert.Equal(["https://attendance.example.com/api/bridge/users", "https://attendance.example.com/api/bridge/punches"], website.Requests.Select(r => r.Url));
        Assert.All(website.Requests, r => Assert.Equal("att_secret", r.Key));
        Assert.Equal("2026-12-10T08:00:00", website.Requests[1].Body.GetProperty("punches")[0].GetProperty("time").GetString());
        Assert.Equal(0, await _store.CountUnsentPunchesAsync());

        // Nothing new: nothing sent. A renamed user is sent again.
        Assert.Equal(0, await Forwarder.SendAsync(_store, _options, website.Client, Now));
        Assert.Equal(2, website.Requests.Count);
        await _store.UpsertUsersAsync([new("3", "Rifat Hasan"), new("4", "Rony")], Now);
        await Forwarder.SendAsync(_store, _options, website.Client, Now);
        Assert.Equal(1, website.Requests[^1].Body.GetProperty("users").GetArrayLength());
    }

    [Fact]
    public async Task The_status_answer_becomes_commands_for_the_machine()
    {
        await _store.SetAsync(StateKeys.MachineSerial, "NYU7252800300");
        var website = new FakeWebsite { StatusAnswer = """{"getUsers":true,"punchesFrom":"2026-11-10T00:00:00","punchesTo":"2026-12-10T00:00:00"}""" };

        await Forwarder.ReportAsync(_store, _options, website.Client, Now);

        Assert.Equal("NYU7252800300", website.Requests.Single().Body.GetProperty("machineSerial").GetString());
        Assert.Equal("C:1:DATA QUERY USERINFO", await _store.NextCommandAsync(Now));
        Assert.Equal("C:2:" + MachineProtocol.GetPunchesCommand(new DateTime(2026, 11, 10), new DateTime(2026, 12, 10)), await _store.NextCommandAsync(Now));
    }

    [Fact]
    public async Task A_wrong_key_is_explained()
    {
        await _store.AddPunchesAsync([new("3", Now)], Now);
        var website = new FakeWebsite { Status = HttpStatusCode.Unauthorized };
        var error = await Assert.ThrowsAsync<BridgeSendException>(() => Forwarder.SendAsync(_store, _options, website.Client, Now));
        Assert.StartsWith("The website refused the key", error.Message);
        Assert.Equal(1, await _store.CountUnsentPunchesAsync());
    }

    [Fact]
    public void Reads_how_much_the_machine_holds()
    {
        Assert.Equal((21, 5), MachineProtocol.ParseInfoQuery("Ver 8.0.4.2-20210602,21,0,5,192.168.0.201,10,7,12,15,111"));
        Assert.Null(MachineProtocol.ParseInfoQuery(null));
        Assert.Null(MachineProtocol.ParseInfoQuery("Ver 8.0"));
        Assert.Equal((21, 1234), MachineProtocol.ParseInfoAnswer("ID=1&Return=0&CMD=INFO\n~DeviceName=SenseFace 2A\nUserCount=21\nFPCount=0\nTransactionCount=1234\n"));
        Assert.Null(MachineProtocol.ParseInfoAnswer("ID=1&Return=0&CMD=DATA"));
    }

    [Fact]
    public void The_https_certificate_is_made_once_and_used_again()
    {
        var folder = Directory.CreateTempSubdirectory("bridge-cert-").FullName;
        try
        {
            using var first = BridgeCertificate.LoadOrCreate(folder);
            using var again = BridgeCertificate.LoadOrCreate(folder);
            Assert.Equal(first.Thumbprint, again.Thumbprint);
            Assert.True(again.HasPrivateKey);
            Assert.True(again.NotAfter > DateTime.Now.AddYears(9));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Theory]
    [InlineData("", "k", "Set ServerUrl and ApiKey")]
    [InlineData("http://attendance.example.com", "k", "ServerUrl must start with https://")]
    [InlineData("http://localhost:5300", "k", null)]
    [InlineData("https://attendance.example.com", "k", null)]
    public void Settings_are_checked(string url, string key, string? problem)
    {
        var result = new BridgeOptions { ServerUrl = url, ApiKey = key }.Problem();
        if (problem is null)
            Assert.Null(result);
        else
            Assert.StartsWith(problem, result);
    }

    private sealed record SentRequest(string Url, string? Key, JsonElement Body);

    private sealed class FakeWebsite : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];
        public bool Down { get; set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string StatusAnswer { get; set; } = """{"getUsers":false}""";
        public HttpClient Client => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
                throw new HttpRequestException("No internet");
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add(new SentRequest(request.RequestUri!.ToString(), request.Headers.GetValues("X-Api-Key").Single(), body));
            var answer = request.RequestUri!.AbsolutePath.EndsWith("/status") ? StatusAnswer : "{}";
            return new HttpResponseMessage(Status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
