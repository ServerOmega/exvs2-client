using System.Text.Json;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class ResearchPreferenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-research-test-" + Guid.NewGuid().ToString("N"));
    public ResearchPreferenceTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public void Missing_preferences_default_on_and_saved_false_survives_reload()
    {
        Assert.True(new ClientSettings().ResearchUploads);
        Assert.True(JsonSerializer.Deserialize<ClientSettings>("{}")!.ResearchUploads);
        Assert.False(JsonSerializer.Deserialize<ClientSettings>("{\"ResearchUploads\":false}")!.ResearchUploads);
        var s = new ResearchConsentStore(_dir, Assert.Fail);
        var original = s.Get(3);
        Assert.True(original.Enabled);
        s.Set(3, false, DateTimeOffset.UtcNow);
        var reloaded = new ResearchConsentStore(_dir, Assert.Fail);
        Assert.False(reloaded.Get(3).Enabled);
        Assert.True(reloaded.Get(4).Enabled);
        Assert.NotEqual(original.Epoch, reloaded.Get(3).Epoch);
        reloaded.Set(3, true, DateTimeOffset.UtcNow);
        Assert.NotEqual(original.Epoch, reloaded.Get(3).Epoch);
    }

    [Fact]
    public void Missing_client_settings_default_on_but_damaged_settings_do_not_reenable_an_opt_out()
    {
        Assert.True(ClientSettings.Load(_dir).ResearchUploads);
        File.WriteAllText(Path.Combine(_dir, "client.json"), """{"researchUploads":false}""");
        Assert.False(ClientSettings.Load(_dir).ResearchUploads);
        File.WriteAllText(Path.Combine(_dir, "client.json"), "{bad");
        Assert.False(ClientSettings.Load(_dir).ResearchUploads);
        File.WriteAllText(Path.Combine(_dir, "client.json"), "null");
        Assert.False(ClientSettings.Load(_dir).ResearchUploads);
    }

    [Fact]
    public void Unreadable_preferences_fail_closed_with_visible_diagnostic()
    {
        File.WriteAllText(Path.Combine(_dir, "research-consent.json"), "{bad");
        var messages = new List<string>();
        var s = new ResearchConsentStore(_dir, messages.Add);
        Assert.False(s.Get(3).Enabled);
        Assert.Single(messages);
        s.Set(3, false, DateTimeOffset.UtcNow);
        Assert.False(new ResearchConsentStore(_dir, Assert.Fail).Get(3).Enabled);
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
