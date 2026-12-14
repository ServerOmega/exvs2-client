using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] All seven languages (en, ja, zh-Hant, zh-Hans, ko, es, pt) have the same keys, placeholders, notice and offline fonts.</summary>
public class I18nTests
{
    static string Text(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);
    static Dictionary<string, string> Table(string locale) => JsonSerializer.Deserialize<Dictionary<string, string>>(Text($"i18n.{locale}.json"))!;
    static string[] Placeholders(string s) => Regex.Matches(s, @"\{\d+\}").Select(m => m.Value).OrderBy(s => s).ToArray();
    static readonly string[] Pages = { "index", "card", "players", "games", "cabs", "replays", "binds", "patches", "updates", "settings", "logs", "setup", "event", "history", "stats", "friends", "rooms", "room", "leaderboard", "home" };

    [Fact]
    public void Tables_have_every_key_and_the_same_placeholders()
    {
        var en = Table("en");
        Assert.True(en.Count > 2500);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = Table(loc);
            Assert.Equal(en.Keys.OrderBy(k => k), t.Keys.OrderBy(k => k));
            foreach (var (key, value) in t)
            {
                Assert.False(string.IsNullOrWhiteSpace(value), $"{loc}: {key}");
                Assert.Equal(Placeholders(en[key]), Placeholders(value));
                Assert.DoesNotContain("〔" + en[key] + "〕", value); // a pseudo-localized test table must not ship
            }
            foreach (var key in new[] { "i18n.mt.short", "i18n.mt.banner", "i18n.mt.report", "i18n.mt.dismiss", "i18n.mt.about_body" })
                Assert.True(t.ContainsKey(key), $"{loc}: {key}");
            if (loc != "en") Assert.NotEqual(en["i18n.mt.banner"], t["i18n.mt.banner"]);
        }
    }

    [Fact]
    public void No_missing_data_i18n_keys_or_picker_notice_keys()
    {
        var en = Table("en");
        foreach (var page in Pages)
        {
            var html = Text(page + ".html");
            Assert.Contains("/theme.js", html);  // theme.js loads i18n.js before the page scripts
            foreach (Match m in Regex.Matches(html, "data-i18n=\"([^\"]+)\"")) Assert.True(en.ContainsKey(m.Groups[1].Value), m.Value);
            foreach (Match m in Regex.Matches(html, "data-i18n-attr=\"([^\"]+)\""))
                foreach (var pair in m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Assert.True(en.ContainsKey(pair.Split(':')[1]), pair);
        }
        foreach (Match m in Regex.Matches(Text("i18n.js"), "[\"'](i18n\\.[a-z_.]+)[\"']")) Assert.True(en.ContainsKey(m.Groups[1].Value), m.Value);
        Assert.Contains("data-i18n-picker=\"settings\"", Text("settings.html"));
        Assert.Contains("data-i18n-picker=\"setup\"", Text("setup.html"));
        Assert.Contains("i18n.mt.about_body", Text("settings.html"));
        Assert.Contains("i18n.js", Text("theme.js"));
        Assert.Contains("navigator.languages", Text("i18n.js"));
        Assert.Contains("localStorage", Text("i18n.js"));
        Assert.Contains("MutationObserver", Text("i18n.js"));
        Assert.Contains("issues/new", Text("i18n.js"));
    }

    [Fact]
    public void Cjk_font_manifest_covers_table_characters_and_assets_are_small_offline_woff2()
    {
        var coverage = JsonSerializer.Deserialize<Dictionary<string, string>>(Text("fonts.cjk.coverage.json"))!;
        foreach (var (loc, tag) in new[] { ("zh-Hant", "TC"), ("zh-Hans", "SC"), ("ko", "KR") })
        {
            var chars = coverage[loc].ToHashSet();
            foreach (var c in string.Concat(Table(loc).Values))
                if (c > '\u024f' && !char.IsWhiteSpace(c)) Assert.True(chars.Contains(c), $"{loc}: U+{(int)c:X4} '{c}' — regenerate fonts with tools/i18n/build-fonts.py");
            foreach (var weight in new[] { "Regular", "Bold" })
            {
                var bytes = ClientWeb.Asset($"fonts.cjk.NotoSans{tag}-Sub-{weight}.woff2")!;
                Assert.InRange(bytes.Length, 20_000, 250_000);
                Assert.Equal("wOF2", Encoding.ASCII.GetString(bytes, 0, 4));
            }
        }
        Assert.Contains("SIL OPEN FONT LICENSE", Text("fonts.cjk.OFL-Noto.txt"));
        Assert.Contains("line-break:strict", Text("i18n.css"));
        Assert.Contains("word-break:keep-all", Text("i18n.css"));
        Assert.DoesNotContain("fonts.googleapis.com", Text("i18n.css"));
    }

    [Fact]
    public void Packet_loss_headers_have_their_own_key_and_match_losses_keep_theirs()
    {
        // "Loss" is both a lost match (common.loss) and packet loss (room / netcode table headers, data-i18n).
        var want = new Dictionary<string, string> { ["en"] = "Loss", ["ja"] = "パケットロス", ["zh-Hant"] = "封包遺失", ["zh-Hans"] = "丢包", ["ko"] = "패킷 손실" };
        foreach (var (loc, text) in want) Assert.Equal(text, Table(loc)["extra.packet_loss"]);
        Assert.Equal("Loss", Table("en")["common.loss"]);
        Assert.Equal("負け", Table("ja")["common.loss"]);
        Assert.Equal(2, Regex.Matches(Text("room.js"), "\"data-i18n\": h === \"Loss\" \\? \"extra.packet_loss\"").Count);
        Assert.Equal(2, Regex.Matches(Text("app.js"), "\"data-i18n\": h === \"Loss\" \\? \"extra.packet_loss\"").Count);
    }

    [Fact]
    public void Open_room_and_class_match_have_their_own_keys()
    {
        // "Open" (a room taking players) and "Class" (the Class Match mode) share English text with other strings.
        var open = new Dictionary<string, string> { ["en"] = "Open", ["ja"] = "受付中", ["zh-Hant"] = "開放中", ["zh-Hans"] = "开放中", ["ko"] = "열림" };
        var mode = new Dictionary<string, string> { ["en"] = "Class", ["ja"] = "クラスマッチ", ["zh-Hant"] = "階級對戰", ["zh-Hans"] = "阶级对战", ["ko"] = "클래스 매치" };
        foreach (var (loc, text) in open) Assert.Equal(text, Table(loc)["extra.room_open"]);
        foreach (var (loc, text) in mode) Assert.Equal(text, Table(loc)["extra.mode_class"]);
        Assert.Contains("\"data-i18n\": r.open ? \"extra.room_open\" : null", Text("rooms.js"));
    }

    [Fact]
    public void Class_tiers_stay_in_latin_letters_and_use_the_games_terms()
    {
        // The official site writes the tiers (Pilot / Valiant / Ace / Extreme) in Latin letters in every language;
        // Japanese says クラス / クラスマッチ (階級 was the older system), Korean 클래스.
        var html = Text("rooms.html");
        foreach (var tier in new[] { "Pilot", "Valiant", "Ace", "Extreme" })
            Assert.Equal(2, Regex.Matches(html, $"<option value=\"\\d\"( selected)? translate=\"no\">{tier}</option>").Count);
        Assert.Contains("translate: \"no\", text: `${CLS[r.classMin]", Text("rooms.js"));
        Assert.Contains("el(\"td\", { class: \"plclass\", \"data-label\": \"Class/Grade\", translate: \"no\" }", Text("parity.js"));
        Assert.Equal("クラス", Table("ja")["common.class"]);
        Assert.Equal("클래스", Table("ko")["common.class"]);
        Assert.DoesNotContain(Table("ja").Values, v => v.Contains("階級"));
        Assert.DoesNotContain(Table("ko").Values, v => v.Contains("계급"));
    }

    [Fact]
    public void English_plural_endings_are_dropped_outside_english()
    {
        // "Create {0} cab{1}": {1} is "s" (or "s are" / " is") only in English; i18n.js empties it for other locales.
        var js = Text("i18n.js");
        Assert.Contains("[A-Za-z]\\{(\\d+)\\}", js);
        Assert.Contains("var PLURAL = /^(?:e?s)?(?: (?:is|are|was|were|has|have))?$/;", js);
        Assert.Contains("if (p.suffix[n] && PLURAL.test(a)) { args[n] = \"\"; continue; }", js);
        var plural = new Regex(@"^(?:e?s)?(?: (?:is|are|was|were|has|have))?$");
        foreach (var a in new[] { "", "s", "es", "s are", " is", " has" }) Assert.Matches(plural, a);
        foreach (var a in new[] { "2", "Pilot", "s of" }) Assert.DoesNotMatch(plural, a);
    }

    [Fact]
    public void Simplified_chinese_uses_mainland_wording()
    {
        // tools/i18n/gen-zh-hans.py: OpenCC tw2sp leaves Server C words and a few broken compounds ("Partner name" -> 搭文件名).
        var hans = Table("zh-Hans");
        foreach (var bad in new[] { "搭文件", "拷贝", "激活", "注销", "连接端口", "调度", "自订", "侦测", "影格", "重播", "文件案", "补丁过", "不补丁", "回滚" })
            Assert.DoesNotContain(hans.Values, v => v.Contains(bad));
        Assert.Equal("丢包", hans["extra.packet_loss"]);
        Assert.Equal("还原", hans["common.go_back"]);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Auto", "")]
    [InlineData(" JA ", "ja")]
    [InlineData("ZH-hANT", "zh-Hant")]
    [InlineData("zh-Hans", "zh-Hans")]
    [InlineData("KO", "ko")]
    [InlineData("en", "en")]
    [InlineData("es", "es")]
    [InlineData("PT", "pt")]
    [InlineData("pt-BR", "pt")]
    [InlineData("pt_BR", "pt")]
    [InlineData("pt-PT", "pt")]
    [InlineData("es-419", "es")]
    [InlineData("es-ES", "es")]
    [InlineData("es-MX", "es")]
    [InlineData("ES-mx", "es")]
    [InlineData("en-US", "en")]
    [InlineData("zh", null)]
    [InlineData("zh-TW", null)]
    [InlineData("fr-CA", null)]
    [InlineData("pt-", null)]
    [InlineData("pt-BR/../x", null)]
    [InlineData("fr", null)]
    [InlineData("../../en", null)]
    [InlineData(null, null)]
    public void Normalizes_only_supported_locales(string? input, string? expected) => Assert.Equal(expected, ClientI18n.Normalize(input));

    [Fact]
    public void Spanish_and_portuguese_are_listed_detected_and_really_translated()
    {
        Assert.Contains("es", ClientI18n.Locales);
        Assert.Contains("pt", ClientI18n.Locales);
        var js = Text("i18n.js");
        Assert.Contains("[\"es\", \"Español\"]", js);
        Assert.Contains("[\"pt\", \"Português\"]", js);
        Assert.Contains("if (/^es(?:[-_]|$)/.test(l)) return \"es\";", js);
        Assert.Contains("if (/^pt(?:[-_]|$)/.test(l)) return \"pt\";", js);
        // Only Japanese and Chinese join "First sentence. Second sentence." parts without a space.
        Assert.Contains("outp.join(loc === \"ja\" || loc.indexOf(\"zh\") === 0 ? \"\" : \" \")", js);

        var en = Table("en");
        // English words that can stay as they are: game terms, product names, file and shell commands, SVG / HTML templates.
        var english = new Regex(@"\b(the|and|you|your|this|that|with|from|please|press|click|will|have|are|is|can|then|when)\b");
        foreach (var loc in new[] { "es", "pt" })
        {
            var t = Table(loc);
            Assert.Equal(en.Count, t.Count);
            // Not a copy of English: nearly every string differs (the same ones stay English in both: markup, commands, game terms).
            var same = t.Keys.Count(k => t[k] == en[k]);
            Assert.InRange(same, 0, en.Count / 8);
            foreach (var (key, value) in t)
            {
                if (value == en[key]) continue;
                var plain = Regex.Replace(value, "<[^>]*>", "");
                Assert.False(english.IsMatch(plain), $"{loc}: {key} still has English words: {value}");
            }
            // Longer sentences of English must really be translated (not just a name or an acronym).
            foreach (var key in en.Keys)
                if (Regex.IsMatch(en[key], @"^[A-Z][a-z]+ [a-z]+ [a-z]+ [a-z]+") && !en[key].Contains('<'))
                    Assert.NotEqual(en[key], t[key]);
            Assert.Equal("Live Monitor", t["common.live_monitor"]);
            Assert.Equal("Servidores", t["common.servers"]);
            Assert.Equal("Usar este servidor", t["app.use_this_server"]);
            Assert.DoesNotContain(t.Values, v => v.Contains("roll" + "back", StringComparison.OrdinalIgnoreCase));
        }
        // Neutral Spanish, not Spain-only wording (no vosotros forms, "computadora", "costo").
        var es = Table("es");
        Assert.DoesNotContain(es.Values, v => v.Contains("vosotros") || v.Contains(" hacéis") || v.Contains("ordenador"));
        Assert.Equal("Esta computadora, una cabina", es["setup.this_computer_one_cab"]);
        // The about-translations note names both new languages, in every table.
        Assert.Contains("Spanish and Portuguese", en["i18n.mt.about_body"]);
        Assert.Contains("スペイン語", Table("ja")["i18n.mt.about_body"]);
        Assert.Contains("스페인어", Table("ko")["i18n.mt.about_body"]);
        Assert.Contains("español", es["i18n.mt.about_body"]);
        Assert.Contains("português", Table("pt")["i18n.mt.about_body"]);
    }

    [Fact]
    public async Task Language_routes_fonts_validation_origin_checks_and_persistence()
    {
        await using var c = await TestClient.Start();
        Assert.Equal("", new ClientSettings().Language);
        foreach (var loc in ClientI18n.Locales)
        {
            var r = await c.Http.GetAsync($"i18n/{loc}.json");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("application/json", r.Content.Headers.ContentType?.MediaType);
            Assert.Contains("i18n.mt.banner", await r.Content.ReadAsStringAsync());
            await c.Post("api/op/language", new { language = loc });
            Assert.Equal(loc, ClientSettings.Load(c.Data).Language);
            Assert.Equal(loc, (await c.Get("api/i18n"))["language"]!.GetValue<string>());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("i18n/fr.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("fonts/cjk/nope.woff2")).StatusCode);
        foreach (var name in new[] { "i18n.js", "i18n.css", "fonts/cjk/NotoSansTC-Sub-Regular.woff2", "fonts/cjk/OFL-Noto.txt" })
        {
            var r = await c.Http.GetAsync(name);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            // [2026-12-06 perf] never served from a stale cache: revalidated every time (no-cache + a content tag), see StaticAssetsTests
            Assert.True(r.Headers.CacheControl!.NoCache);
            Assert.NotNull(r.Headers.ETag);
        }
        var bad = await c.PostRaw("api/op/language", new { language = "fr" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        c.Http.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var cross = await c.PostRaw("api/op/language", new { language = "en" });
        Assert.Equal(HttpStatusCode.Forbidden, cross.StatusCode);
        c.Http.DefaultRequestHeaders.Remove("Origin");
        await c.Post("api/op/language", new { language = "auto" });
        Assert.Equal("", ClientSettings.Load(c.Data).Language);
    }

    [Fact]
    public void Home_lm_status_card_is_titled_live_monitor()
    {
        // The Home card shows for official / Lite / custom LM too, so it is not named "Stand-in LM".
        // The Settings mode options for the built-in stand-in keep their own strings.
        var home = Text("home.js");
        Assert.Contains("light(lmDot, \"Live Monitor\"", home);
        Assert.DoesNotContain("\"Stand-in LM\", ...lines", home);
        foreach (var loc in ClientI18n.Locales)
            Assert.Equal("Live Monitor", Table(loc)["common.live_monitor"]);
        Assert.Equal("Stand-in · Local LM (built-in, default)", Table("en")["settings.stand_in_local_lm_built"]);
        Assert.Equal("Stand-in · Relay to a hub (built-in)", Table("en")["settings.stand_in_relay_to_a"]);
        Assert.Equal("Stand-in LM · {0}", Table("en")["app.stand_in_lm_x"]);
    }

    [Fact]
    public void Long_settings_hints_do_not_hang_placeholder_lookup()
    {
        // Switching language runs every text node through the placeholder regexes in i18n.js. Settings has long hints
        // (the Client window / web view paragraph is one) that are not exact table entries; without skipping patterns
        // whose required literals are missing, one paragraph took several seconds and froze the web UI.
        var js = Text("i18n.js");
        Assert.Contains(@"var lits = v.split(/\{\d+\}/).filter(function (p) { return p.length >= 2; });", js);
        Assert.Contains("if (s.indexOf(p.lits[li]) < 0) { miss = true; break; }", js);
        Assert.Contains("WebView2 on Windows, WebKitGTK on Linux", Text("settings.html"));

        var en = Table("en");
        var exact = new HashSet<string>();
        var pats = new List<(string[] Lits, Regex Re, string Key)>();
        foreach (var (key, raw) in en)
        {
            var v = Regex.Replace(raw, @"\s+", " ").Trim();
            if (v.Length == 0) continue;
            if (!Regex.IsMatch(v, @"\{\d+\}"))
            {
                exact.Add(v);
                continue;
            }
            if (Regex.Replace(v, @"\{\d+\}", "").Trim().Length < 2) continue;
            // Same escape set as i18n.js (not .NET Regex.Escape, which also escapes { }).
            var escaped = Regex.Replace(v, @"[.*+?^$()|[\]\\]", m => "\\" + m.Value);
            var pattern = "^" + Regex.Replace(escaped, @"\\?\{(\d+)\\?\}", "(.*?)") + "$";
            try { pats.Add((Regex.Split(v, @"\{\d+\}").Where(part => part.Length >= 2).ToArray(), new Regex(pattern, RegexOptions.CultureInvariant), key)); }
            catch (ArgumentException) { }
        }

        bool Matches(string src, out string? key)
        {
            key = null;
            var s = Regex.Replace(src, @"\s+", " ").Trim();
            if (exact.Contains(s)) { key = ""; return true; }
            foreach (var p in pats)
            {
                var miss = false;
                foreach (var lit in p.Lits) if (s.IndexOf(lit, StringComparison.Ordinal) < 0) { miss = true; break; }
                if (miss) continue;
                if (!p.Re.IsMatch(s)) continue;
                key = p.Key;
                return true;
            }
            return false;
        }

        Assert.True(Matches("Team 1s", out var teamKey));
        Assert.Equal("common.team_x_x", teamKey);
        Assert.True(Matches("3 / 16 cabs", out var cabsKey));
        Assert.Equal("extra.x_of_x_cabs", cabsKey);

        var chunks = Regex.Matches(Text("settings.html"), @">([^<]{2,})<").Select(m => m.Groups[1].Value).ToList();
        chunks.Add(new string('A', 2000));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        foreach (var chunk in chunks) Matches(chunk, out _);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 250, $"placeholder lookup over Settings text took {sw.ElapsedMilliseconds} ms");
    }
}
