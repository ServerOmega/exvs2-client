using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class ResearchOutboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-research-queue-test-" + Guid.NewGuid().ToString("N"));
    public ResearchOutboxTests() => Directory.CreateDirectory(_dir);
    private static ResearchOutbox.Item Item(string key = "observation-a", long card = 1) =>
        new(key, Guid.NewGuid().ToString("N"), card, "epoch", "https://mm.example", "scoped-token-for-tests", "{\"v\":1}", DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    [Fact]
    public async Task Corrupt_persistent_items_fail_closed_instead_of_faulting_the_upload_loop()
    {
        File.WriteAllText(Path.Combine(_dir, "research-outbox.json"), """{"Items":[{"Body":"{}"}],"Done":{}}""");
        var logs = new List<string>();
        await using var q = new ResearchOutbox(_dir, (_, _) => true, (_, _) => throw new InvalidOperationException(), logs.Add);
        await q.SendDueAsync();
        Assert.Equal(0, q.Pending);
        Assert.Single(logs);
        Assert.Contains("could not be read", logs[0]);
    }

    [Fact]
    public async Task Restart_preserves_immutable_report_identity_and_ack_deduplicates()
    {
        var item = Item();
        await using (var first = new ResearchOutbox(_dir, (_, _) => true, (_, _) => throw new InvalidOperationException(), Assert.Fail))
            Assert.True(first.Enqueue(item));
        var sends = new List<ResearchOutbox.Item>();
        await using (var second = new ResearchOutbox(_dir, (_, _) => true, (i, _) =>
        { sends.Add(i); return Task.FromResult(new ResearchSendResult(ResearchSendStatus.Accepted)); }, Assert.Fail))
        {
            await second.SendDueAsync();
            Assert.Equal(item.ReportId, Assert.Single(sends).ReportId);
            Assert.Equal(item.Body, sends[0].Body);
            Assert.Equal(0, second.Pending);
            Assert.False(second.Enqueue(Item()));
        }
        await using var third = new ResearchOutbox(_dir, (_, _) => true, (_, _) => throw new InvalidOperationException(), Assert.Fail);
        Assert.False(third.Enqueue(Item()));
    }

    [Fact]
    public async Task Opt_out_cancels_inflight_and_removes_pending_without_starting_more_sends()
    {
        var enabled = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var q = new ResearchOutbox(_dir, (_, _) => enabled, async (_, ct) =>
        {
            calls++;
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new ResearchSendResult(ResearchSendStatus.Accepted);
        }, _ => { });
        q.Enqueue(Item("a")); q.Enqueue(Item("b"));
        var sending = q.SendDueAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        enabled = false;
        await q.PurgeAsync(1);
        await sending;
        Assert.Equal(1, calls);
        Assert.Equal(0, q.Pending);
        Assert.False(q.Enqueue(Item("c")));
        await q.SendDueAsync();
        Assert.Equal(1, calls);
        await using var reloaded = new ResearchOutbox(_dir, (_, _) => enabled, (_, _) => throw new InvalidOperationException(), _ => { });
        Assert.Equal(0, reloaded.Pending);
        Assert.DoesNotContain("scoped-token", File.ReadAllText(Path.Combine(_dir, "research-outbox.json")));
    }

    [Fact]
    public async Task Retry_after_is_bounded_and_unsupported_server_drops_remaining_reports_once()
    {
        var now = DateTimeOffset.UtcNow;
        var calls = 0;
        var logs = new List<string>();
        await using var q = new ResearchOutbox(_dir, (_, _) => true, (_, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? new ResearchSendResult(ResearchSendStatus.Retry, TimeSpan.FromMinutes(2))
                : new ResearchSendResult(ResearchSendStatus.Unsupported));
        }, logs.Add) { Now = () => now };
        q.Enqueue(Item("a"));
        await q.SendDueAsync();
        await q.SendDueAsync();
        Assert.Equal(1, calls);
        now = now.AddMinutes(2).AddSeconds(1);
        q.Enqueue(Item("b"));
        await q.SendDueAsync();
        Assert.Equal(2, calls);
        Assert.Equal(0, q.Pending);
        Assert.Equal(2, logs.Count);
        Assert.DoesNotContain(logs, x => x.Contains("scoped-token"));
    }

    [Fact]
    public async Task Expiry_and_capacity_bound_persistent_work()
    {
        var logs = new List<string>();
        await using var q = new ResearchOutbox(_dir, (_, _) => true, (_, _) => throw new InvalidOperationException(), logs.Add);
        for (var i = 0; i < ResearchOutbox.MaxItems; i++) Assert.True(q.Enqueue(Item("o" + i)));
        Assert.False(q.Enqueue(Item("overflow")));
        q.Now = () => DateTimeOffset.UtcNow.AddHours(25);
        await q.SendDueAsync();
        Assert.Equal(0, q.Pending);
        Assert.Contains(logs, x => x.Contains("full"));
        Assert.Contains(logs, x => x.Contains("Expired"));
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
