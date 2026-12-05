using Exvs2.CardServer.AdminProto.Audit;
using Exvs2.CardServer.AdminProto.Service;
using Exvs2.CardServer.AdminProto.Store;

namespace Exvs2.CardServer.AdminProto.Tests;

internal sealed class ManualTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

internal static class Demo
{
    // Demo pilots (see AdminStore.CreateDemo): 1 ALPHA, 2 BRAVO, 3 CHARLIE, 4 DELTA; 200000001 is a remote pilot.
    public const long Alpha = 100000001, Bravo = 100000002, Charlie = 100000003, Delta = 100000004, Remote = 200000001, Unknown = 300000009;

    public static (AdminService Svc, AdminStore Store, ManualTime Time) Create(string? auditPath = null)
    {
        var time = new ManualTime();
        var store = AdminStore.CreateDemo(time.Now);
        return (new AdminService(store, new AuditLog(auditPath), time), store, time);
    }

    /// <summary>Every secret in the demo store, to assert none of them leaks.</summary>
    public static IEnumerable<string> Secrets(AdminStore s) =>
        s.Cards.Values.SelectMany(c => new[] { c.ChipId, c.AccessCode, c.InvitationCode });

    public static AdminException Throws(Action a) => Assert.Throws<AdminException>(a);
}
