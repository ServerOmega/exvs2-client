namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] The Client's log view must not be able to end the process (3:20 AM PT crash).
/// [2026-12-01] The log moved from the Client window to Home in the web UI; UI-thread layout faults stay non-fatal.</summary>
public class ClientLogScrollTests
{
    private static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] {
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")), "src" }.Concat(p).ToArray()));

    [Fact]
    public void Home_log_is_capped_and_only_scrolls_when_already_at_the_end()
    {
        var js = Src("Exvs2.CardServer", "Web", "wwwroot", "home.js");
        Assert.Contains("const CAP = 2000", js);
        Assert.Contains("if (lines.length > CAP) lines.splice(0, lines.length - CAP);", js);
        Assert.Contains("if (near && !sel) box.scrollTop = box.scrollHeight;", js);
        Assert.Contains("text: fmt(l)", js);   // textContent only
        Assert.DoesNotContain("innerHTML", js);
    }

    [Fact]
    public void Layout_errors_on_the_UI_thread_are_logged_not_fatal()
    {
        var src = Src("Exvs2.Client", "App.cs");
        Assert.Contains("Dispatcher.UIThread.UnhandledException +=", src);
        Assert.Contains("IsLayoutFault(e.Exception)", src);
        Assert.Contains("e.Handled = true", src);
        Assert.False(File.Exists(Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")), "src", "Exvs2.Client", "MainWindow.cs")));
    }
}
