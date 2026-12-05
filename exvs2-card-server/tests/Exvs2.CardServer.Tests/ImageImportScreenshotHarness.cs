using System.Text.Json;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Docs screenshots only: EXVS2_IMAGE_IMPORT_SHOTS=&lt;folder&gt; starts a Client with invented data and a
/// synthetic imported pictures copy (tiny placeholder files, no game art). Writes url.txt and login.json
/// and waits for &lt;folder&gt;/done. Does nothing in normal test runs.
/// </summary>
public sealed class ImageImportScreenshotHarness
{
    [Fact]
    public async Task Serve_SettingsAndSetup_ForImportScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_IMAGE_IMPORT_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);

        var src = Path.Combine(Path.GetTempPath(), "exvs2-import-shots-src");
        if (Directory.Exists(src)) Directory.Delete(src, true);
        var www = Path.Combine(src, "mm-server", "wwwroot");
        Directory.CreateDirectory(Path.Combine(www, "images", "mobile_suits"));
        Directory.CreateDirectory(Path.Combine(www, "images", "pilots"));
        Directory.CreateDirectory(Path.Combine(www, "data"));
        var tiny = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 1, 2, 3 };
        File.WriteAllBytes(Path.Combine(www, "images", "mobile_suits", "1.webp"), tiny);
        File.WriteAllBytes(Path.Combine(www, "images", "mobile_suits", "8.webp"), tiny);
        File.WriteAllBytes(Path.Combine(www, "images", "pilots", "10_0.webp"), tiny);
        File.WriteAllBytes(Path.Combine(www, "images", "pilots", "20_0.webp"), tiny);
        File.WriteAllText(Path.Combine(www, "data", "MobileSuits.json"), "[{\"Id\":1,\"Value\":\"Gundam\",\"Pilot\":10}]");

        await using var c = await TestClient.Start();
        c.Rt.Settings.Name = "Sample Arcade";
        CardImageImport.Run(c.Rt, www);
        // Public-safe source path in the manifest (the real temp path is never shown).
        var manPath = Path.Combine(CardImageImport.PathOf(c.Data), CardImageImport.ManifestName);
        var man = CardImageImport.ReadManifest(c.Data);
        if (man is not null)
        {
            man.Source = @"C:\Games\EXVS2IB_V29\_re\mm-server\wwwroot";
            File.WriteAllText(manPath, JsonSerializer.Serialize(man, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true }));
        }

        var login = FakeCard.Make(701);
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        File.WriteAllText(Path.Combine(outDir, "login.json"), JsonSerializer.Serialize(new { accessCode = login.AccessCode, chipId = login.ChipId }));
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 9000 && !File.Exists(done); i++) await Task.Delay(100);
    }
}
