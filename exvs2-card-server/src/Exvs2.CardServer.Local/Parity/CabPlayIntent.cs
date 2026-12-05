namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// Play and Stop are explicit intents, never a toggle of the last painted label. If the button disagrees with a live
/// process check, refresh the UI instead of doing the opposite action (a stale Stop must never start a cab).
/// </summary>
public static class CabPlayIntent
{
    public enum Kind { Start, Stop }
    public enum Action { Start, Stop, Refresh }

    public static Action Decide(Kind intent, bool isRunning) =>
        intent == Kind.Stop
            ? (isRunning ? Action.Stop : Action.Refresh)
            : (isRunning ? Action.Refresh : Action.Start);
}
