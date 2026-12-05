using Exvs2.CardServer.AdminProto.Model;

namespace Exvs2.CardServer.AdminProto.Validation;

public sealed record ValidationError(string Path, string Message);

public static class SettingsValidator
{
    public const int MaxFavouriteSuits = 12;
    public const int MaxPlaylist = 30;
    public const int MaxStages = 30;
    public const int MaxLevel = 100;

    public static List<ValidationError> Validate(CardSettings s)
    {
        var e = new List<ValidationError>();
        void Text(string path, string? v, int min, int max) { var r = TextRules.Check(v, min, max); if (r is not null) e.Add(new(path, r)); }

        Text("profile.playerName", s.Profile.PlayerName, 1, TextRules.PlayerNameMax);

        foreach (var (name, set) in new[] { ("default", s.Titles.Default), ("triad", s.Titles.Triad), ("classMatch", s.Titles.ClassMatch) })
            Text($"titles.{name}.customText", set.CustomText, 0, TextRules.MessageMax);

        if (s.Bgm.Playlist.Count > MaxPlaylist) e.Add(new("bgm.playlist", $"at most {MaxPlaylist} entries"));
        if (s.Bgm.Playlist.Any(x => x == 0)) e.Add(new("bgm.playlist", "ids must be positive"));
        if (s.Display.PreferredStages.Count > MaxStages) e.Add(new("display.preferredStages", $"at most {MaxStages} entries"));
        if (s.Display.PreferredStages.Distinct().Count() != s.Display.PreferredStages.Count) e.Add(new("display.preferredStages", "duplicate stage"));

        foreach (var key in s.Navigator.Costumes.Keys) IdKey(e, "navigator.costumes", key);

        if (s.FavouriteSuits.Count > MaxFavouriteSuits) e.Add(new("favouriteSuits", $"at most {MaxFavouriteSuits} suits"));
        for (int i = 0; i < s.FavouriteSuits.Count; i++)
        {
            var f = s.FavouriteSuits[i];
            if (f.SuitId == 0) e.Add(new($"favouriteSuits[{i}].suitId", "pick a suit"));
            if (f.BgmPlaylist.Count > MaxPlaylist) e.Add(new($"favouriteSuits[{i}].bgmPlaylist", $"at most {MaxPlaylist} entries"));
        }
        if (s.FavouriteSuits.Where(f => f.SuitId != 0).GroupBy(f => f.SuitId).Any(g => g.Count() > 1))
            e.Add(new("favouriteSuits", "the same suit is listed twice"));

        foreach (var key in s.SuitLooks.PilotCostumes.Keys) IdKey(e, "suitLooks.pilotCostumes", key);
        foreach (var key in s.SuitLooks.Skins.Keys) IdKey(e, "suitLooks.skins", key);

        foreach (var (mode, phases) in new[] { ("solo", s.Messages.Solo), ("team", s.Messages.Team), ("instantTeam", s.Messages.InstantTeam) })
        foreach (var (phase, set) in new[] { ("pre", phases.Pre), ("during", phases.During), ("post", phases.Post) })
        foreach (var (slot, m) in new[] { ("up", set.Up), ("down", set.Down), ("left", set.Left), ("right", set.Right), ("start", set.Start), ("end", set.End) })
            Text($"messages.{mode}.{phase}.{slot}.text", m.Text, 0, TextRules.MessageMax);

        if (s.Stickers.Trackers.Count != 3) e.Add(new("stickers.trackers", "exactly 3 trackers"));
        for (int i = 0; i < s.Stickers.Trackers.Count; i++)
            Text($"stickers.trackers[{i}].customText", s.Stickers.Trackers[i].CustomText, 0, TextRules.MessageMax);
        foreach (var key in s.Stickers.PerSuit.Keys) IdKey(e, "stickers.perSuit", key);

        foreach (var key in s.Gamepad.Buttons.Keys)
            if (!GamepadSettings.ButtonKeys.Contains(key)) e.Add(new($"gamepad.buttons.{key}", "unknown button"));

        if (s.Training.CpuLevel > MaxLevel) e.Add(new("training.cpuLevel", $"0 to {MaxLevel}"));
        if (s.Training.ExBurstLevel > MaxLevel) e.Add(new("training.exBurstLevel", $"0 to {MaxLevel}"));
        if (s.Training.Armor == ArmorMode.Revive) e.Add(new("training.armor", "\"revive\" can only be picked in the game"));
        return e;
    }

    private static void IdKey(List<ValidationError> e, string path, string key)
    {
        if (!uint.TryParse(key, out var v) || v == 0 || key != v.ToString()) e.Add(new($"{path}.{key}", "key must be a positive id"));
    }
}
