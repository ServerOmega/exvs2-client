namespace Exvs2.CardServer.AdminProto.Model;

// Card settings, grouped as in docs/ADMIN-FEATURES.md §1. Game content ids (suits, BGM, titles, stamps, ...) are
// opaque positive integers until the M0 capture spec says what the cab accepts. 0 means "none / game default".
// Every class has defaults so a JSON Merge Patch that resets a field with null lands on a sane value.

public sealed class CardSettings
{
    public ProfileSettings Profile { get; set; } = new();
    public TitleSettings Titles { get; set; } = new();
    public BgmSettings Bgm { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public NavigatorSettings Navigator { get; set; } = new();
    public List<FavouriteSuit> FavouriteSuits { get; set; } = new();
    public SuitLookSettings SuitLooks { get; set; } = new();
    public MessageSettings Messages { get; set; } = new();
    public StickerSettings Stickers { get; set; } = new();
    public GamepadSettings Gamepad { get; set; } = new();
    public TrainingSettings Training { get; set; } = new();
}

public sealed class ProfileSettings
{
    public string PlayerName { get; set; } = "PILOT";
    public bool ShowRecord { get; set; } = true;
    public bool ShowLevel { get; set; } = true;
}

public sealed class TitleSlot
{
    public uint TextId { get; set; }
    public uint BackgroundId { get; set; }
    public uint EffectId { get; set; }
    public uint OrnamentId { get; set; }
}

public sealed class TitleSet
{
    public TitleSlot Main { get; set; } = new();
    public TitleSlot Sub1 { get; set; } = new();
    public TitleSlot Sub2 { get; set; } = new();
    public string CustomText { get; set; } = "";
}

public sealed class TitleSettings
{
    public TitleSet Default { get; set; } = new();
    public TitleSet Triad { get; set; } = new();
    public TitleSet ClassMatch { get; set; } = new();
}

public enum BgmPlayMode { None, InOrder, Shuffle }

public sealed class BgmSettings
{
    public BgmPlayMode PlayMode { get; set; } = BgmPlayMode.None;
    public List<uint> Playlist { get; set; } = new();
    /// <summary>"Game commentary" mode: the cab ignores the BGM play settings while it is on.</summary>
    public bool CommentaryMode { get; set; }
}

public sealed class DisplaySettings
{
    public bool FixedRadarAngle { get; set; }
    public bool QuickStart { get; set; }
    public uint GaugeDesignId { get; set; }
    public uint LockOnMarkerColor { get; set; }
    public List<uint> PreferredStages { get; set; } = new();
}

public sealed class NavigatorSettings
{
    public uint MenuNavigatorId { get; set; }
    public uint BattleNavigatorId { get; set; }
    public bool AdviceInBattle { get; set; } = true;
    public bool NotificationsInBattle { get; set; } = true;
    /// <summary>Navigator id (as text) -> alternative costume id. Only navigators that have costumes.</summary>
    public Dictionary<string, uint> Costumes { get; set; } = new();
}

public sealed class FavouriteSuit
{
    public uint SuitId { get; set; }
    public uint BurstType { get; set; }
    public uint BattleNavigatorId { get; set; }
    public uint GaugeDesignId { get; set; }
    public BgmPlayMode BgmPlayMode { get; set; } = BgmPlayMode.None;
    public List<uint> BgmPlaylist { get; set; } = new();
}

public sealed class SuitLookSettings
{
    /// <summary>Suit id (as text) -> alternative pilot costume id.</summary>
    public Dictionary<string, uint> PilotCostumes { get; set; } = new();
    /// <summary>Suit id (as text) -> alternative suit skin id.</summary>
    public Dictionary<string, uint> Skins { get; set; } = new();
}

public enum MessagePosition { Center, BottomLeft }

/// <summary>One message slot: custom text, or a stamp id (stamp wins when both are set; 0 = no stamp).</summary>
public sealed class MessageSlot
{
    public string Text { get; set; } = "";
    public uint StampId { get; set; }
}

public sealed class MessageSet
{
    public MessageSlot Up { get; set; } = new();
    public MessageSlot Down { get; set; } = new();
    public MessageSlot Left { get; set; } = new();
    public MessageSlot Right { get; set; } = new();
    public MessageSlot Start { get; set; } = new();
    public MessageSlot End { get; set; } = new();
}

public sealed class MessagePhases
{
    public MessageSet Pre { get; set; } = new();
    public MessageSet During { get; set; } = new();
    public MessageSet Post { get; set; } = new();
}

public sealed class MessageSettings
{
    public MessagePosition Position { get; set; } = MessagePosition.Center;
    public bool AllowReceive { get; set; } = true;
    /// <summary>When on, the cab ignores the four directional custom texts.</summary>
    public bool AutoCommand { get; set; }
    public MessagePhases Solo { get; set; } = new();
    public MessagePhases Team { get; set; } = new();
    public MessagePhases InstantTeam { get; set; } = new();
}

public sealed class StickerTracker
{
    public uint Type { get; set; }
    public uint TextId { get; set; }
    public string CustomText { get; set; } = "";
}

public sealed class SuitSticker
{
    public bool ExtraPose { get; set; }
    public bool UseCutInAsPilotImage { get; set; }
    public uint PilotImageCostumeId { get; set; }
    public List<uint> Poses { get; set; } = new();
}

public sealed class StickerSettings
{
    public uint BackgroundId { get; set; }
    public uint SubBackgroundId { get; set; }
    public uint EffectId { get; set; }
    public List<StickerTracker> Trackers { get; set; } = new() { new(), new(), new() };
    /// <summary>Suit id (as text) -> that suit's sticker settings.</summary>
    public Dictionary<string, SuitSticker> PerSuit { get; set; } = new();
}

public enum GamepadStyle { Default, Xbox, PlayStation, Switch }

public sealed class GamepadSettings
{
    public GamepadStyle Style { get; set; } = GamepadStyle.Default;
    public bool CommandDisplay { get; set; } = true;
    /// <summary>Pad button -> game action id. Keys are limited to <see cref="ButtonKeys"/>.</summary>
    public Dictionary<string, uint> Buttons { get; set; } = new();

    public static readonly IReadOnlyList<string> ButtonKeys =
        new[] { "square", "triangle", "cross", "circle", "l1", "r1", "l2", "r2", "l3", "r3" };
}

public enum ArmorMode { Normal, Invincible, Revive }

public sealed class TrainingSettings
{
    public uint CpuSuitId { get; set; }
    public uint BurstType { get; set; }
    public uint CpuLevel { get; set; }
    public uint ExBurstLevel { get; set; }
    public bool DamageDisplay { get; set; } = true;
    public bool CpuAutoGuard { get; set; }
    public bool CommandHint { get; set; } = true;
    public ArmorMode Armor { get; set; } = ArmorMode.Normal;
    public bool CpuAutoHeal { get; set; }
    public bool InfiniteExGauge { get; set; }
    public bool FastReload { get; set; }
}
