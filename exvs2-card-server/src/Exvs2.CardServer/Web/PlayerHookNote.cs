namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-16] Which small player-list word to put under a name for this Client's own card.
/// <paramref name="folderState"/> is <see cref="SetupHookStep.Classify"/>: "old" is an older EXVS2 hook, "other" is a DLL that is not an EXVS2 hook.
/// <paramref name="relayUnsupported"/> is the matchmaker presence word <c>updateNeeded: relay_unsupported</c>, which already labels this card's hook as having no relay support.
/// Ready, test, missing and gone say nothing. No new file check: both inputs are signals the Client already has.
/// </summary>
public static class PlayerHookNote
{
    public const string Older = "older";
    public const string Different = "different";
    public const string Both = "both";

    public static string? Word(string? folderState, bool relayUnsupported)
    {
        var different = folderState == "other";
        var older = folderState == "old" || relayUnsupported;
        if (older && different) return Both;
        if (older) return Older;
        if (different) return Different;
        return null;
    }
}
