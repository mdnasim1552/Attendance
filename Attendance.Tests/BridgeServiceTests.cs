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
    private readonly MachineBlocking _blocking;

    public BridgeServiceTests()
    {
        _store = new LocalStore(_file);
        _blocking = new MachineBlocking(_store);
    }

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

        await Forwarder.ReportAsync(_store, _blocking, _options, website.Client, Now);

        Assert.Equal("NYU7252800300", website.Requests.Single().Body.GetProperty("machineSerial").GetString());
        // The machine takes several commands in one answer, one per line.
        Assert.Equal("C:1:DATA QUERY USERINFO\nC:2:" + MachineProtocol.GetPunchesCommand(new DateTime(2026, 11, 10), new DateTime(2026, 12, 10)),
            await _store.NextCommandAsync(Now));
        Assert.Equal("OK", await _store.NextCommandAsync(Now));
    }

    // ---------- Blocking people on the machine ----------

    private const string User8 = "USER PIN=8\tName=Nasim.Uddin\tPri=0\tPasswd=\tCard=\tGrp=1\tTZ=0000000000000000\tVerify=0";
    private const string Finger8 = "FP PIN=8\tFID=6\tSize=4\tValid=1\tTMP=AAAA";
    private const string Face8 = "BIODATA Pin=8\tNo=0\tIndex=0\tValid=1\tDuress=0\tType=9\tMajorVer=40\tMinorVer=1\tFormat=0\tTmp=FACE";

    [Fact]
    public void Reads_user_and_fingerprint_records_in_each_form_the_machine_sends()
    {
        var records = MachineProtocol.ParseRecords("OPERLOG",
            $"OPLOG 4\t0\t2026-12-10 09:00:00\t8\n{User8}\n{Finger8}\n{Face8}\nUSERPIC PIN=8\tFileName=8.jpg\tSize=3\tContent=/9j/\nFP PIN=8;x\tFID=1\tTMP=BAD\n");
        Assert.Equal([("8", "USERINFO", ""), ("8", "FINGERTMP", "6"), ("8", "BIODATA", "9/0/0"), ("8", "USERPIC", "")],
            records.Select(r => (r.Pin, r.Kind, r.Slot)));
        Assert.Equal("PIN=8\tFID=6\tSize=4\tValid=1\tTMP=AAAA", records[1].Data);

        // Newer firmware: no first word, the post's table says what the lines are.
        Assert.Equal(("12", "FINGERTMP", "3"), MachineProtocol.ParseRecords("fingertmp", "pin=12\tfid=3\tsize=4\tvalid=1\ttmp=CCCC")
            .Select(r => (r.Pin, r.Kind, r.Slot)).Single());
        // A fingerprint line is never taken for a user (its name would be lost).
        Assert.Empty(MachineProtocol.ParseUsers("PIN=12\tFID=3\tSize=4\tValid=1\tTMP=CCCC\n"));

        Assert.Equal("DATA UPDATE USERINFO PIN=8\tName=Nasim.Uddin\tPri=0\tPasswd=\tCard=\tGrp=1\tTZ=0000000000000000\tVerify=0",
            MachineProtocol.UserCommand("8", User8[5..] + "\tStartDatetime=0\tEndDatetime=0", null));
        Assert.Equal("DATA UPDATE USERINFO PIN=8\tName=Nasim\tPri=0", MachineProtocol.UserCommand("8", null, "Nasim\n"));
        Assert.Equal("DATA UPDATE USERPIC PIN=8\tSize=3\tContent=/9j/", MachineProtocol.RestoreCommand("USERPIC", "PIN=8\tFileName=8.jpg\tSize=3\tContent=/9j/"));
        Assert.True(MachineProtocol.HasCardOrPassword("PIN=3\tName=Rifat\tCard=[0012345678]"));
        Assert.False(MachineProtocol.HasCardOrPassword("PIN=3\tName=Rifat\tCard=[0000000000]\tPasswd="));
    }

    [Fact]
    public async Task Blocking_saves_the_fingerprints_then_removes_the_user_and_unblocking_puts_them_back()
    {
        await _store.UpsertUsersAsync([new("8", "Nasim.Uddin")], Now);

        await _blocking.ApplyAsync(["8"], null, Now);
        Assert.Equal("C:1:DATA QUERY USERINFO PIN=8\nC:2:DATA QUERY FINGERTMP PIN=8\nC:3:DATA QUERY BIODATA PIN=8", await _store.NextCommandAsync(Now));
        Assert.Equal(new BlockReport("8", MachineBlock.Saving, 0, null), Assert.Single(await _blocking.ReportAsync()));

        // The machine sends what it holds. Another user's fingerprint in the same post is not kept.
        Assert.Equal(2, await _blocking.ReceiveRecordsAsync("OPERLOG", $"{User8}\n{Finger8}\nFP PIN=9\tFID=1\tSize=4\tValid=1\tTMP=BBBB\n", Now));
        Assert.Equal(1, await _blocking.ReceiveRecordsAsync("BIODATA", Face8, Now));
        await _store.CommandsDoneAsync([(1, 0), (2, 0), (3, 0)], Now.AddSeconds(5));
        await _blocking.ContinueAsync(Now.AddSeconds(5));
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddSeconds(6)));                 // records may still be arriving
        await _blocking.ContinueAsync(Now.AddSeconds(25));
        Assert.Equal("C:4:DATA DELETE USERINFO PIN=8", await _store.NextCommandAsync(Now.AddSeconds(25)));
        Assert.Equal(new BlockReport("8", MachineBlock.Removing, 2, null), Assert.Single(await _blocking.ReportAsync()));

        await _store.CommandsDoneAsync([(4, 0)], Now.AddSeconds(30));
        await _blocking.ContinueAsync(Now.AddSeconds(30));
        Assert.Equal(new BlockReport("8", MachineBlock.Blocked, 2, null), Assert.Single(await _blocking.ReportAsync()));

        // The same list again, or no list at all (an older website), changes nothing.
        await _blocking.ApplyAsync(["8"], null, Now.AddMinutes(1));
        await _blocking.ApplyAsync(null, null, Now.AddMinutes(1));
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddMinutes(1)));

        // Unblocked: the user goes back first, then each saved record as the machine sent it.
        await _blocking.ApplyAsync([], null, Now.AddMinutes(2));
        Assert.Equal(
            "C:5:DATA UPDATE USERINFO PIN=8\tName=Nasim.Uddin\tPri=0\tPasswd=\tCard=\tGrp=1\tTZ=0000000000000000\tVerify=0\n" +
            "C:6:DATA UPDATE FINGERTMP PIN=8\tFID=6\tSize=4\tValid=1\tTMP=AAAA\n" +
            "C:7:DATA UPDATE BIODATA Pin=8\tNo=0\tIndex=0\tValid=1\tDuress=0\tType=9\tMajorVer=40\tMinorVer=1\tFormat=0\tTmp=FACE",
            await _store.NextCommandAsync(Now.AddMinutes(2)));
        Assert.Equal(MachineBlock.Restoring, Assert.Single(await _blocking.ReportAsync()).State);
        await _store.CommandsDoneAsync([(5, 0), (6, 0), (7, 0)], Now.AddMinutes(2));
        await _blocking.ContinueAsync(Now.AddMinutes(2));
        Assert.Empty(await _blocking.ReportAsync());

        // The copy is kept until they have punched again, then deleted.
        await _blocking.AfterPunchesAsync([new("8", Now.AddMinutes(-30))]);                   // an old punch, sent again
        Assert.Equal(3, (await _store.GetSavedRecordsAsync("8")).Count);
        await _blocking.AfterPunchesAsync([new("8", Now.AddMinutes(5))]);
        Assert.Empty(await _store.GetSavedRecordsAsync("8"));
        Assert.Empty(await _store.GetBlocksAsync());
    }

    [Fact]
    public async Task A_user_whose_fingerprint_the_machine_does_not_send_is_not_removed()
    {
        await _blocking.ApplyAsync(["8", "bad pin", "9\tx"], null, Now);                     // only a real machine number is used
        Assert.Equal(["8"], (await _store.GetBlocksAsync()).Keys);
        await _store.NextCommandAsync(Now);
        await _blocking.ReceiveRecordsAsync("OPERLOG", User8, Now);                           // the user record, but no fingerprint or face
        await _store.CommandsDoneAsync([(1, 0), (2, -1), (3, -1)], Now);
        await _blocking.ContinueAsync(Now);
        await _blocking.ContinueAsync(Now.AddSeconds(20));

        var failed = Assert.Single(await _blocking.ReportAsync());
        Assert.Equal(MachineBlock.Failed, failed.State);
        Assert.StartsWith("The machine did not send this user's fingerprint or face", failed.Error);
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddSeconds(20)));                // not removed

        // The same list does not start it again by itself; "Try again" on the website does.
        await _blocking.ApplyAsync(["8"], null, Now.AddMinutes(1));
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddMinutes(1)));
        await _blocking.ApplyAsync(["8"], 42, Now.AddMinutes(1));
        Assert.StartsWith("C:4:DATA QUERY USERINFO PIN=8", await _store.NextCommandAsync(Now.AddMinutes(1)));

        // A machine that never answers the questions: given up after a while, and again nobody is removed.
        await _blocking.ContinueAsync(Now.AddMinutes(5));
        await _blocking.ContinueAsync(Now.AddMinutes(5).AddSeconds(20));
        Assert.Equal(MachineBlock.Failed, Assert.Single(await _blocking.ReportAsync()).State);
        Assert.Equal("OK", await _store.NextCommandAsync(Now.AddMinutes(6)));

        // Unblocked while still on the machine: just forgotten, with what was saved.
        await _blocking.ApplyAsync([], 42, Now.AddMinutes(7));
        Assert.Empty(await _blocking.ReportAsync());
        Assert.Empty(await _store.GetSavedRecordsAsync("8"));
    }

    [Fact]
    public async Task A_record_the_machine_refuses_to_take_back_keeps_the_copy_and_is_tried_again()
    {
        await _blocking.ApplyAsync(["8"], null, Now);
        await _store.NextCommandAsync(Now);
        await _blocking.ReceiveRecordsAsync("OPERLOG", $"{User8}\n{Finger8}", Now);
        await _store.CommandsDoneAsync([(1, 0), (2, 0), (3, -1)], Now);
        await _blocking.ContinueAsync(Now);
        await _blocking.ContinueAsync(Now.AddSeconds(20));
        await _store.NextCommandAsync(Now.AddSeconds(20));
        await _store.CommandsDoneAsync([(4, 0)], Now.AddSeconds(21));
        await _blocking.ContinueAsync(Now.AddSeconds(21));
        Assert.Equal(MachineBlock.Blocked, Assert.Single(await _blocking.ReportAsync()).State);

        await _blocking.ApplyAsync([], null, Now.AddMinutes(1));
        await _store.NextCommandAsync(Now.AddMinutes(1));
        await _store.CommandsDoneAsync([(5, 0), (6, -1002)], Now.AddMinutes(1));
        await _blocking.ContinueAsync(Now.AddMinutes(1));
        var failed = Assert.Single(await _blocking.ReportAsync());
        Assert.Equal((MachineBlock.UnblockFailed, "The machine refused 1 of the 2 records put back (code -1002)."), (failed.State, failed.Error));
        Assert.Equal(2, (await _store.GetSavedRecordsAsync("8")).Count);

        // "Try again" writes everything back again.
        await _blocking.ApplyAsync([], 7, Now.AddMinutes(2));
        Assert.StartsWith("C:7:DATA UPDATE USERINFO PIN=8\tName=Nasim.Uddin", await _store.NextCommandAsync(Now.AddMinutes(2)));
        await _store.CommandsDoneAsync([(7, 0), (8, 0)], Now.AddMinutes(2));
        await _blocking.ContinueAsync(Now.AddMinutes(2));
        Assert.Empty(await _blocking.ReportAsync());
    }

    [Fact]
    public async Task The_website_says_who_is_blocked_and_is_told_how_it_stands()
    {
        var website = new FakeWebsite { StatusAnswer = """{"getUsers":false,"blocked":["8"],"blocksRetry":null}""" };

        await Forwarder.ReportAsync(_store, _blocking, _options, website.Client, Now);
        Assert.Equal(0, website.Requests[0].Body.GetProperty("blocks").GetArrayLength());
        Assert.True(_blocking.HasNews);                                                       // so the next report goes at once

        await Forwarder.ReportAsync(_store, _blocking, _options, website.Client, Now);
        var block = website.Requests[1].Body.GetProperty("blocks")[0];
        Assert.Equal(("8", "Saving"), (block.GetProperty("pin").GetString(), block.GetProperty("state").GetString()));
        Assert.False(_blocking.HasNews);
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
    [InlineData("https://attendance.example.com", "", "Set ServerUrl and ApiKey")]
    [InlineData("attendance.example.com", "k", "ServerUrl must be the website's address")]
    [InlineData("ftp://attendance.example.com", "k", "ServerUrl must be the website's address")]
    [InlineData("http://attendance.example.com", "k", null)]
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

    [Theory]
    [InlineData("http://attendance.example.com", true)]
    [InlineData("http://localhost:5300", false)]
    [InlineData("https://attendance.example.com", false)]
    [InlineData("", false)]
    public void An_http_website_works_but_is_warned_about(string url, bool warned)
    {
        var settings = new BridgeOptions { ServerUrl = url, ApiKey = "k" };
        Assert.Equal(warned, settings.Warning() is not null);
        if (warned)
            Assert.Null(settings.Problem());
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
