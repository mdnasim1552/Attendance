namespace Attendance.Bridge;

/// <summary>How blocking one user on the machine stands (kept in LocalStore, table blocks).</summary>
public sealed class MachineBlock
{
    /// <summary>The machine is being asked for the user's records; they are still on it.</summary>
    public const string Saving = "Saving";

    /// <summary>Their records are saved; the machine is being told to remove them.</summary>
    public const string Removing = "Removing";

    /// <summary>Removed from the machine: it refuses them.</summary>
    public const string Blocked = "Blocked";

    /// <summary>Could not be blocked; they are still on the machine.</summary>
    public const string Failed = "Failed";

    /// <summary>The user and their saved records are being written back.</summary>
    public const string Restoring = "Restoring";

    /// <summary>The machine refused something that was written back.</summary>
    public const string UnblockFailed = "UnblockFailed";

    /// <summary>Back on the machine. The saved copy is kept until they have punched again, in case something was lost.</summary>
    public const string Restored = "Restored";

    public string Status { get; set; } = Saving;
    public string? Name { get; set; }

    /// <summary>When this status began (this PC's clock).</summary>
    public DateTime At { get; set; }

    /// <summary>The commands of this step the machine has not answered yet.</summary>
    public List<long> Pending { get; set; } = [];

    public int Sent { get; set; }
    public int Refused { get; set; }
    public int? RefusedCode { get; set; }

    /// <summary>When the machine had answered every question (its records may still arrive a moment later).</summary>
    public DateTime? AnsweredAt { get; set; }

    /// <summary>The command that removes the user.</summary>
    public long? RemoveCommand { get; set; }

    /// <summary>How many fingerprint / face records are saved.</summary>
    public int Saved { get; set; }

    public string? Error { get; set; }

    public bool IsHalfWay => Status is Saving or Removing or Restoring;
}

/// <summary>What the website is told about one blocked user (in the status report).</summary>
public sealed record BlockReport(string Pin, string State, int Saved, string? Error);

/// <summary>
/// Blocks people on the machine for the website's People page. This machine has no "blocked" switch that it obeys,
/// so the only way to make it refuse someone is to remove them, which would lose their fingerprint and face. So:
/// <list type="number">
/// <item>the machine is asked for everything it holds about the user, and a copy is kept on this PC;</item>
/// <item>the user is removed from the machine, which now refuses them;</item>
/// <item>to unblock, the user and every saved record are written back, exactly as the machine sent them.</item>
/// </list>
/// <list type="bullet">
/// <item>A user is removed only when a fingerprint or face of theirs was saved, or they use a card or password
/// (which the user record carries). Otherwise the block fails and says so, and nothing is lost.</item>
/// <item>The copies stay in App_Data\bridge.db on this PC: they are never sent to the website. Only records of
/// users being blocked are kept, and they are deleted once the person has punched again after being put back.</item>
/// <item>The website sends the whole list of who should be blocked with every status answer, so a lost answer or a
/// restart changes nothing: this PC works towards that list.</item>
/// </list>
/// </summary>
public sealed class MachineBlocking(LocalStore store)
{
    /// <summary>How long after the machine answered the questions its records may still arrive (they come as posts of their own).</summary>
    public static readonly TimeSpan SaveGrace = TimeSpan.FromSeconds(15);

    /// <summary>A question handed to the machine and not answered for this long counts as "not supported".</summary>
    public static readonly TimeSpan NoAnswerAfter = TimeSpan.FromMinutes(3);

    private const string RetryKey = "blocks-retry";

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>False once no block is half-way: the machine's calls then cost nothing here.</summary>
    private volatile bool _halfWay = true;

    /// <summary>True when something changed that the website has not been told yet (it is then told at once).</summary>
    public bool HasNews { get; private set; }

    /// <summary>
    /// Works towards the website's list: starts blocking who is on it, starts putting back who is no longer on it.
    /// <paramref name="wanted"/> null (an older website) changes nothing. A new <paramref name="retry"/> number means
    /// the super admin pressed "Try again": what failed is started again.
    /// </summary>
    public async Task ApplyAsync(IReadOnlyCollection<string>? wanted, long? retry, DateTime now)
    {
        if (wanted is null)
            return;
        await _lock.WaitAsync();
        try
        {
            var retryText = retry?.ToString();
            var again = retryText is not null && retryText != await store.GetAsync(RetryKey);
            var pins = wanted.Select(p => p?.Trim() ?? "").Where(MachineProtocol.IsPin).ToHashSet();
            var blocks = await store.GetBlocksAsync();

            foreach (var pin in pins)
            {
                var block = blocks.GetValueOrDefault(pin);
                // Not blocked yet, put back earlier, half put back, or failed and to be tried again: block (again).
                if (block is null or { Status: MachineBlock.Restored or MachineBlock.UnblockFailed } || (block.Status == MachineBlock.Failed && again))
                    await StartSavingAsync(pin, now);
            }

            foreach (var (pin, block) in blocks.Where(b => !pins.Contains(b.Key)))
            {
                switch (block.Status)
                {
                    case MachineBlock.Blocked:
                        await StartRestoringAsync(pin, block, now);
                        break;
                    case MachineBlock.UnblockFailed when again:
                        await StartRestoringAsync(pin, block, now);
                        break;
                    case MachineBlock.Saving or MachineBlock.Failed:
                        // Still on the machine: nothing to put back, and the copy is not needed.
                        await store.RemoveBlockAsync(pin);
                        await store.DeleteSavedRecordsAsync(pin);
                        HasNews = true;
                        break;
                    // Removing: once the machine has answered they are blocked, and are put back at the next list.
                    // Restoring, Restored: on their way back, or back.
                }
            }
            if (again)
                await store.SetAsync(RetryKey, retryText);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Keeps the records the machine sent about users who are being blocked; records of anyone else are not kept.
    /// Returns how many were kept.
    /// </summary>
    public async Task<int> ReceiveRecordsAsync(string? table, string body, DateTime now)
    {
        if (!_halfWay)
            return 0;
        var records = MachineProtocol.ParseRecords(table, body);
        if (records.Count == 0)
            return 0;
        await _lock.WaitAsync();
        try
        {
            var saving = (await store.GetBlocksAsync()).Where(b => b.Value.Status is MachineBlock.Saving or MachineBlock.Removing)
                .Select(b => b.Key).ToHashSet();
            records = records.Where(r => saving.Contains(r.Pin)).ToList();
            return records.Count == 0 ? 0 : await store.SaveRecordsAsync(records, now);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Moves blocks that are half-way on, from the machine's answers: once it has answered the questions (and had a
    /// moment to send the records) the user is removed, or the block fails when nothing of theirs was saved; once it
    /// has removed them they are blocked; once it has taken everything back they are unblocked.
    /// Called each time the machine asks for commands or answers one.
    /// </summary>
    public async Task ContinueAsync(DateTime now)
    {
        if (!_halfWay)
            return;
        await _lock.WaitAsync();
        try
        {
            var halfWay = (await store.GetBlocksAsync()).Where(b => b.Value.IsHalfWay).ToList();
            if (halfWay.Count == 0)
            {
                _halfWay = false;
                return;
            }
            foreach (var (pin, block) in halfWay)
            {
                var changed = await ReadAnswersAsync(block, now);
                changed |= block.Status switch
                {
                    MachineBlock.Saving => await AfterSavingAsync(pin, block, now),
                    MachineBlock.Restoring => AfterRestoring(block, now),
                    _ => false
                };
                if (changed)
                    await store.SaveBlockAsync(pin, block);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Someone put back on the machine has used it since: their saved fingerprints are no longer needed.</summary>
    public async Task AfterPunchesAsync(IReadOnlyCollection<MachinePunch> punches)
    {
        if (punches.Count == 0)
            return;
        await _lock.WaitAsync();
        try
        {
            foreach (var (pin, block) in (await store.GetBlocksAsync()).Where(b => b.Value.Status == MachineBlock.Restored))
            {
                if (!punches.Any(p => p.Pin == pin && p.Time > block.At))
                    continue;
                await store.DeleteSavedRecordsAsync(pin);
                await store.RemoveBlockAsync(pin);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Who is being blocked, blocked or being put back, for the website.</summary>
    public async Task<List<BlockReport>> ReportAsync()
    {
        HasNews = false;
        return (await store.GetBlocksAsync()).Where(b => b.Value.Status != MachineBlock.Restored)
            .Select(b => new BlockReport(b.Key, b.Value.Status, b.Value.Saved, b.Value.Error)).ToList();
    }

    // ---------- Steps ----------

    private async Task StartSavingAsync(string pin, DateTime now)
    {
        var block = new MachineBlock { Status = MachineBlock.Saving, Name = await store.GetUserNameAsync(pin), At = now };
        foreach (var question in MachineProtocol.SaveQuestions(pin))
            block.Pending.Add(await store.QueueCommandAsync(question, now));
        block.Sent = block.Pending.Count;
        await SaveAsync(pin, block);
    }

    /// <summary>The user goes back on the machine first, then every saved record. Still blocked until the machine has answered them all.</summary>
    private async Task StartRestoringAsync(string pin, MachineBlock block, DateTime now)
    {
        var saved = await store.GetSavedRecordsAsync(pin);
        var user = saved.FirstOrDefault(s => s.Kind == MachineProtocol.UserKind)?.User;
        block.Pending = [await store.QueueCommandAsync(MachineProtocol.UserCommand(pin, user, block.Name), now)];
        foreach (var record in saved.Where(s => s.Kind != MachineProtocol.UserKind))
            block.Pending.Add(await store.QueueCommandAsync($"DATA UPDATE {record.Kind} PIN={pin}", now, record.Id));
        block.Status = MachineBlock.Restoring;
        block.At = now;
        block.Sent = block.Pending.Count;
        block.Refused = 0;
        block.RefusedCode = null;
        block.AnsweredAt = null;
        block.RemoveCommand = null;
        block.Error = null;
        await SaveAsync(pin, block);
    }

    private async Task SaveAsync(string pin, MachineBlock block)
    {
        await store.SaveBlockAsync(pin, block);
        _halfWay = true;
        HasNews = true;
    }

    /// <summary>Takes the machine's answers to this step's commands. Returns true when the block changed.</summary>
    private async Task<bool> ReadAnswersAsync(MachineBlock block, DateTime now)
    {
        if (block.Pending.Count == 0)
            return false;
        var states = await store.GetCommandStatesAsync(block.Pending);
        var answered = states.Where(s => s.Done).ToList();

        // Questions handed out long ago and never answered: this machine does not know them.
        if (block.Status == MachineBlock.Saving && answered.Count < states.Count &&
            states.Where(s => !s.Done).All(s => s.FirstGivenAt is DateTime given && now - given >= NoAnswerAfter))
        {
            await store.GiveUpCommandsAsync(states.Where(s => !s.Done).Select(s => s.Id).ToList(), now);
            answered = states.Select(s => s with { Done = true, Return = s.Done ? s.Return : LocalStore.NoAnswer }).ToList();
        }
        if (answered.Count == 0)
            return false;

        foreach (var answer in answered)
        {
            block.Pending.Remove(answer.Id);
            if (answer.Return is not (null or 0))
            {
                block.Refused++;
                block.RefusedCode = answer.Return;
            }
            if (block.Status == MachineBlock.Removing && answer.Id == block.RemoveCommand)
            {
                block.Status = answer.Return is null or 0 ? MachineBlock.Blocked : MachineBlock.Failed;
                block.Error = block.Status == MachineBlock.Failed ? $"The machine refused to remove this user (code {answer.Return})." : null;
                block.At = now;
                HasNews = true;
            }
        }
        if (block.Pending.Count == 0)
            block.AnsweredAt = now;
        return true;
    }

    private async Task<bool> AfterSavingAsync(string pin, MachineBlock block, DateTime now)
    {
        if (block.Pending.Count > 0 || block.AnsweredAt is not DateTime answered || now - answered < SaveGrace)
            return false;
        var saved = await store.GetSavedRecordsAsync(pin);
        var templates = saved.Count(s => s.Kind is not (MachineProtocol.UserKind or MachineProtocol.PhotoKind));
        if (templates == 0 && !MachineProtocol.HasCardOrPassword(saved.FirstOrDefault(s => s.Kind == MachineProtocol.UserKind)?.User))
        {
            block.Status = MachineBlock.Failed;
            block.Error = "The machine did not send this user's fingerprint or face, so they were not removed (they would have to enrol again).";
        }
        else
        {
            block.Status = MachineBlock.Removing;
            block.Saved = templates;
            block.RemoveCommand = await store.QueueCommandAsync(MachineProtocol.RemoveUserCommand(pin), now);
            block.Pending = [block.RemoveCommand.Value];
            block.Sent = 1;
            block.Refused = 0;
            block.RefusedCode = null;
        }
        block.At = now;
        block.AnsweredAt = null;
        HasNews = true;
        return true;
    }

    private bool AfterRestoring(MachineBlock block, DateTime now)
    {
        if (block.Pending.Count > 0)
            return false;
        if (block.Refused == 0)
            block.Status = MachineBlock.Restored;
        else
        {
            block.Status = MachineBlock.UnblockFailed;
            block.Error = $"The machine refused {block.Refused} of the {block.Sent} records put back (code {block.RefusedCode}).";
        }
        block.At = now;
        HasNews = true;
        return true;
    }
}
