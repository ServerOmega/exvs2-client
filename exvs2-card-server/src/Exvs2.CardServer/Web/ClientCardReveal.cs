using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-10] "Show access code" on Cabs &gt; Cards in cabs: shows one card's full access code to the person at this PC,
/// so a player can find the code of a card the Client keeps sealed. Only a browser on this PC may ask (like "Use the card
/// in …"), only from this web UI, and it is rate-limited like access-code sign-in. A card PIN is not asked for, the same
/// as "Use the card in …" on this PC. The code is never logged; the reveal is audited with the masked tail only.
/// </summary>
public static class ClientCardReveal
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const string Route = "/api/op/cards/access-code";
    public const string LocalOnlyMessage = "Access codes can only be shown on the PC running the Client.";

    public sealed class RevealBody { public string? Kind { get; set; } public string? Id { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        app.MapPost(Route, async (HttpContext h) =>
        {
            h.Response.Headers["Cache-Control"] = "no-store";
            h.Response.Headers["Pragma"] = "no-cache";
            sec.RevealBackoff(h);
            sec.RevealCounted(h);
            // Same test as the loopback "Use the card in …" sign-in: the request comes from this PC and names it as loopback.
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", LocalOnlyMessage);
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");

            RevealBody b;
            try { b = await JsonSerializer.DeserializeAsync<RevealBody>(h.Request.Body, Json, h.RequestAborted) ?? new RevealBody(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            var id = (b.Id ?? "").Trim();
            if (id.Length is 0 or > 64) throw new ApiException(400, "card", "Pick a card first.");

            CardIdentity? card;
            string what, masked;
            try
            {
                if (b.Kind == "cab")
                {
                    var f = rt.Games.List().FirstOrDefault(x => x.Id == id) ?? throw new ApiException(404, "card", "No such game folder.");
                    card = CabCard(rt, f);
                    what = "the card in " + f.Name;
                }
                else if (b.Kind == "saved")
                {
                    if (rt.Games.Vault.Get(id) is null) throw new ApiException(404, "card", "That card isn't in Your cards.");
                    card = rt.Games.Vault.Identity(id);
                    what = "a saved card";
                }
                else throw new ApiException(400, "card", "Pick a card first.");
            }
            catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            { throw new ApiException(409, "io", "This PC couldn't open that card's saved code."); }

            if (card is null || string.IsNullOrWhiteSpace(card.AccessCode))
                throw new ApiException(404, "no_card", "This cab has no card to show.");
            var code = CardIdentity.Norm(card.AccessCode);
            masked = CardIdentity.Mask(code);
            var line = $"Showed the access code of {what} ({masked}) on this PC.";
            rt.Log.Info("cards", line);
            try { ctx.Cards.Audit("operator", "card.access_code_shown", null, line); } catch (Exception) { }
            return Results.Json(new { accessCode = code, masked }, Json);
        });
    }

    /// <summary>The card the cab actually uses, the same choice "Use the card in …" makes: its Client card when that is on,
    /// otherwise the folder's card.ini.</summary>
    static CardIdentity? CabCard(ClientRuntime rt, GameFolderEntry f)
    {
        CardIdentity? ident = null;
        if (rt.Games.CabCards.Get(f.Id) is { UseClientCard: true }) ident = rt.Games.CabCards.Identity(f.Id);
        if (ident is { Valid: true }) return ident;
        return CardIdentity.ReadFolder(f.Path);
    }
}
