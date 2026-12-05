using Exvs2.CardServer.Core.Config;
using Rsp = Exvs2.CardServer.Protocol.Game.Response.Types;

namespace Exvs2.CardServer.Core.Game;

/// <summary>
/// Builds LoadGameData.fes_setting, the open window that makes the cab show EVENT mode. One window per local day
/// (00:00:00 to 23:59:59 in the server's time zone), with that day's rule. Rule numbers and per-rule suit blocklists
/// were observed on the wire from the previous card server (docs/EVENT-MODE.md); no code was copied.
/// </summary>
public static class EventSchedule
{
    public sealed record Rule(string Name, uint Number, string Title, uint[] Blocklist);

    /// <summary>Known rules. Numbers 3, 8 and 9 were never seen on the wire, so they are not offered.</summary>
    public static readonly IReadOnlyList<Rule> Rules = new Rule[]
    {
        new("dualSelect", 1, "Dual Select", Array.Empty<uint>()),
        new("scoreBattle", 2, "Score Battle", Array.Empty<uint>()),
        new("attackScoreBattle", 4, "Attack Score Battle", Array.Empty<uint>()),
        new("attackBoost", 5, "Attack Boost", Array.Empty<uint>()),
        new("unlimitedExBurst", 6, "Unlimited EX Burst", new uint[] { 139, 162, 165 }),
        new("exMugenShooting", 7, "EX Mugen Shooting", new uint[] { 5, 39, 58, 198, 214, 215, 218, 241, 256, 288 }),
        new("oneOnOneAllCost", 10, "1 on 1 (all costs)", new uint[] { 24, 235, 199, 133, 252 }),
    };

    public static readonly Rule Fallback = Rules[2];

    public static Rule? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = name.Trim();
        return Rules.FirstOrDefault(r => r.Name.Equals(n, StringComparison.OrdinalIgnoreCase) || r.Title.Equals(n, StringComparison.OrdinalIgnoreCase)
            || uint.TryParse(n, out var num) && r.Number == num);
    }

    /// <summary>The server's zone: IANA or Windows id, converted either way, else this computer's zone (never throws).</summary>
    public static TimeZoneInfo Zone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { }
            try { if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var w)) return TimeZoneInfo.FindSystemTimeZoneById(w); } catch (Exception) { }
            try { if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var i)) return TimeZoneInfo.FindSystemTimeZoneById(i); } catch (Exception) { }
        }
        return TimeZoneInfo.Local;
    }

    /// <summary>Start (inclusive) and end (inclusive, last second) of the local day containing <paramref name="now"/>, as UTC unix seconds.</summary>
    public static (long Start, long End, DayOfWeek Day) LocalDay(DateTimeOffset now, TimeZoneInfo tz)
    {
        var local = TimeZoneInfo.ConvertTime(now, tz);
        var midnight = local.Date;
        var start = new DateTimeOffset(midnight, tz.GetUtcOffset(midnight));
        var next = midnight.AddDays(1);
        var end = new DateTimeOffset(next, tz.GetUtcOffset(next)).AddSeconds(-1);
        return (start.ToUnixTimeSeconds(), end.ToUnixTimeSeconds(), local.DayOfWeek);
    }

    /// <summary>Today's rule (unknown names fall back to <see cref="Fallback"/>).</summary>
    public static Rule Today(EventConfig cfg, DateTimeOffset now, TimeZoneInfo tz) => Find(cfg.RuleFor(LocalDay(now, tz).Day)) ?? Fallback;

    /// <summary>Null when events are off.</summary>
    public static Rsp.LoadGameData.Types.XrossFesSetting? Build(EventConfig cfg, DateTimeOffset now, TimeZoneInfo tz)
    {
        if (!cfg.Enabled) return null;
        var (start, end, day) = LocalDay(now, tz);
        var rule = Find(cfg.RuleFor(day)) ?? Fallback;
        var s = new Rsp.LoadGameData.Types.XrossFesSetting
        {
            RuleType = rule.Number,
            StartDate = (ulong)start, EndDate = (ulong)end,
            PlayableStartDate = (ulong)start, PlayableEndDate = (ulong)end,
            BurstXrossFlag = cfg.BurstXross,
            Timer = cfg.TimerSeconds is >= 60 and <= 999 ? cfg.TimerSeconds : 210,
            MatchingBorder = cfg.MatchingBorder,
        };
        s.MobileSuitBlocklist.AddRange(rule.Blocklist);
        return s;
    }

    /// <summary>Plain-words status for the operator page.</summary>
    public static object Status(EventConfig cfg, DateTimeOffset now, TimeZoneInfo tz)
    {
        var (start, end, day) = LocalDay(now, tz);
        var week = Enum.GetValues<DayOfWeek>().Select(d => new { day = d.ToString(), rule = (Find(cfg.RuleFor(d)) ?? Fallback).Name }).ToList();
        return new
        {
            enabled = cfg.Enabled, mode = cfg.Mode.Equals("fixed", StringComparison.OrdinalIgnoreCase) ? "fixed" : "weekly",
            fixedRule = (Find(cfg.FixedRule) ?? Fallback).Name,
            today = cfg.Enabled ? (Find(cfg.RuleFor(day)) ?? Fallback).Title : null,
            opensAt = DateTimeOffset.FromUnixTimeSeconds(start).ToOffset(tz.GetUtcOffset(now)).ToString("yyyy-MM-dd HH:mm"),
            closesAt = DateTimeOffset.FromUnixTimeSeconds(end).ToOffset(tz.GetUtcOffset(now)).ToString("yyyy-MM-dd HH:mm:ss"),
            week, rules = Rules.Select(r => new { r.Name, r.Title }),
            timerSeconds = cfg.TimerSeconds,
        };
    }
}
