using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [exvs2-lobbies 2026-11-20] Fixed list of player region tags (docs/REGIONS.md). A matchmaking server has one region
/// code (set by its operator, suggested from the server's own time zone); every player on that server shows it next to
/// their name. The same file is compiled into Server-Infinite, the master server and (copied) the Client, so all sides
/// agree on the codes. Unknown codes are dropped, never guessed.
/// </summary>
/// <remarks>[2026-11-20] Copy of exvs2-lobbies MasterServer/Protocol/RegionCodes.cs (docs/REGIONS.md). Keep the two in step.</remarks>
public static class RegionCodes
{
    public sealed record Region(
        [property: JsonPropertyName("code")] string Code,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("covers")] string Covers);

    public static readonly IReadOnlyList<Region> All = new Region[]
    {
        new("NA", "North America", "USA, Canada"),
        new("CAM", "Central America", "Mexico, Central America, Caribbean"),
        new("SA", "South America", "Brazil, Argentina, Chile, Peru, Colombia and the rest of South America"),
        new("EU", "Europe", "EU/EEA, UK, Switzerland, Balkans, Ukraine, Turkey"),
        new("RU", "Russia / CIS", "Russia, Belarus, Kazakhstan and the other CIS countries"),
        new("ME", "Middle East", "Gulf states, Israel, Jordan, Iraq, Iran"),
        new("AF", "Africa", "All of Africa"),
        new("IN", "South Asia", "India, Pakistan, Bangladesh, Sri Lanka, Nepal"),
        new("CN", "Mainland China", "Mainland China"),
        new("HK", "Hong Kong / Macau", "Hong Kong, Macau"),
        new("TWN", "Taiwan", "Taiwan"),
        new("KR", "Korea", "South Korea"),
        new("JP", "Japan", "Japan"),
        new("SEA", "Southeast Asia", "Singapore, Malaysia, Thailand, Vietnam, Philippines, Indonesia and neighbours"),
        new("AUS", "Australia", "Australia"),
        new("OCE", "Oceania", "New Zealand and the Pacific islands"),
    };

    private static readonly Dictionary<string, Region> ByCode = All.ToDictionary(r => r.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>The canonical code ("na" -> "NA"), or "" for empty/unknown.</summary>
    public static string Clean(string? code) =>
        code is { Length: > 0 and <= 8 } c && ByCode.TryGetValue(c.Trim(), out var r) ? r.Code : "";

    /// <summary>[2026-11-20 player region] A player's explicit "None": show no region chip for them and never fall
    /// back to a detected or server region. Not a region code (Clean("none") is ""), so a server can never be "NONE".</summary>
    public const string None = "NONE";

    /// <summary>[2026-11-21 player region] Default: show the region detected from the Client's public IP (coarse
    /// region only). Stored and sent as "auto". Existing "not set" (empty) values mean Auto. Not a region code.</summary>
    public const string Auto = "AUTO";

    /// <summary>[2026-11-21 player region] A player's own choice: a canonical code, <see cref="None"/>, <see cref="Auto"/>,
    /// or "" (treated as Auto). Unknown codes are "" (Auto). A server can never be "AUTO" or "NONE".</summary>
    public static string CleanPlayer(string? code)
    {
        var t = code?.Trim();
        if (string.IsNullOrEmpty(t)) return "";
        if (t.Equals(None, StringComparison.OrdinalIgnoreCase)) return None;
        if (t.Equals(Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
        return Clean(t);
    }

    /// <summary>True when the choice is Auto or not set (empty / unknown).</summary>
    public static bool IsAuto(string? playerChoice)
    {
        var p = CleanPlayer(playerChoice);
        return p.Length == 0 || p == Auto;
    }

    /// <summary>[2026-11-21 player region] The badge a player shows: their manual pick; Auto / not set uses
    /// <paramref name="detected"/> (from the matchmaker's GeoIP of the connection, never the server's region);
    /// None or no detection is "" (no chip).</summary>
    public static string Shown(string? playerChoice, string? detected = null) => CleanPlayer(playerChoice) switch
    {
        None => "",
        Auto or "" => Clean(detected),
        { Length: > 0 } c => c,
        _ => "",
    };

    /// <summary>Like <see cref="Shown"/>, but null when there is no chip. The second argument is a detected Auto
    /// region, not the matchmaking server's region.</summary>
    public static string? Resolve(string? playerChoice, string? detected = null) =>
        Shown(playerChoice, detected) is { Length: > 0 } s ? s : null;

    public static Region? Find(string? code) => Clean(code) is { Length: > 0 } c ? ByCode[c] : null;

    // ISO 3166-1 alpha-2 -> region. Countries not listed here have no suggestion (the operator picks).
    private static readonly Dictionary<string, string> Countries = Build(new()
    {
        ["NA"] = "US CA PR GU AS VI UM",
        ["CAM"] = "MX GT BZ SV HN NI CR PA CU DO HT JM BS BB TT AG DM GD KN LC VC AW CW BQ SX KY TC VG AI MS BM MQ GP BL MF",
        ["SA"] = "BR AR CL PE CO VE EC BO PY UY GY SR GF FK",
        ["EU"] = "AT BE BG HR CY CZ DK EE FI FR DE GR HU IE IT LV LT LU MT NL PL PT RO SK SI ES SE GB UK IS NO CH LI MC SM VA AD " +
                 "AL BA ME MK RS XK MD UA TR GI IM JE GG FO GL AX",
        ["RU"] = "RU BY KZ KG TJ TM UZ AM AZ GE MN",
        ["ME"] = "AE SA QA KW BH OM YE IL PS JO LB SY IQ IR",
        ["AF"] = "DZ AO BJ BW BF BI CM CV CF TD KM CG CD CI DJ EG GQ ER SZ ET GA GM GH GN GW KE LS LR LY MG MW ML MR MU YT MA MZ " +
                 "NA NE NG RE RW SH ST SN SC SL SO ZA SS SD TZ TG TN UG EH ZM ZW",
        ["IN"] = "IN PK BD LK NP BT MV AF",
        ["CN"] = "CN",
        ["HK"] = "HK MO",
        ["TWN"] = "TW",
        ["KR"] = "KR",
        ["JP"] = "JP",
        ["SEA"] = "SG MY TH VN PH ID KH LA MM BN TL",
        ["AUS"] = "AU CX CC NF",
        ["OCE"] = "NZ FJ PG SB VU NC PF WS TO KI FM MH PW NR TV CK NU",
    });

    private static Dictionary<string, string> Build(Dictionary<string, string> m)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (code, list) in m)
            foreach (var cc in list.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d.TryAdd(cc, code);
        return d;
    }

    /// <summary>Region for an ISO country code ("US" -> "NA"), or "".</summary>
    public static string FromCountry(string? iso2) => iso2?.Trim() is { Length: 2 } c && Countries.TryGetValue(c, out var r) ? r : "";

    // IANA zones that don't follow their continent prefix (checked first), then the continent prefixes.
    private static readonly (string Prefix, string Code)[] Zones =
    {
        ("America/Mexico_City", "CAM"), ("America/Cancun", "CAM"), ("America/Merida", "CAM"), ("America/Monterrey", "CAM"),
        ("America/Matamoros", "CAM"), ("America/Chihuahua", "CAM"), ("America/Ojinaga", "CAM"), ("America/Hermosillo", "CAM"),
        ("America/Mazatlan", "CAM"), ("America/Bahia_Banderas", "CAM"), ("America/Tijuana", "CAM"), ("America/Ciudad_Juarez", "CAM"),
        ("America/Guatemala", "CAM"), ("America/Belize", "CAM"), ("America/El_Salvador", "CAM"), ("America/Tegucigalpa", "CAM"),
        ("America/Managua", "CAM"), ("America/Costa_Rica", "CAM"), ("America/Panama", "CAM"), ("America/Havana", "CAM"),
        ("America/Santo_Domingo", "CAM"), ("America/Port-au-Prince", "CAM"), ("America/Jamaica", "CAM"), ("America/Nassau", "CAM"),
        ("America/Barbados", "CAM"), ("America/Port_of_Spain", "CAM"), ("America/Martinique", "CAM"), ("America/Guadeloupe", "CAM"),
        ("America/Curacao", "CAM"), ("America/Aruba", "CAM"), ("America/Puerto_Rico", "NA"),
        ("America/Sao_Paulo", "SA"), ("America/Argentina", "SA"), ("America/Buenos_Aires", "SA"), ("America/Santiago", "SA"),
        ("America/Lima", "SA"), ("America/Bogota", "SA"), ("America/Caracas", "SA"), ("America/Guayaquil", "SA"),
        ("America/La_Paz", "SA"), ("America/Asuncion", "SA"), ("America/Montevideo", "SA"), ("America/Guyana", "SA"),
        ("America/Paramaribo", "SA"), ("America/Cayenne", "SA"), ("America/Manaus", "SA"), ("America/Fortaleza", "SA"),
        ("America/Recife", "SA"), ("America/Belem", "SA"), ("America/Bahia", "SA"), ("America/Cuiaba", "SA"),
        ("America/Campo_Grande", "SA"), ("America/Porto_Velho", "SA"), ("America/Rio_Branco", "SA"), ("America/Maceio", "SA"),
        ("America/Araguaina", "SA"), ("America/Boa_Vista", "SA"), ("America/Santarem", "SA"), ("America/Noronha", "SA"),
        ("America/Punta_Arenas", "SA"), ("Atlantic/Stanley", "SA"),
        ("Europe/Moscow", "RU"), ("Europe/Samara", "RU"), ("Europe/Volgograd", "RU"), ("Europe/Kirov", "RU"), ("Europe/Saratov", "RU"),
        ("Europe/Ulyanovsk", "RU"), ("Europe/Astrakhan", "RU"), ("Europe/Kaliningrad", "RU"), ("Europe/Minsk", "RU"),
        ("Europe/Istanbul", "EU"),
        ("Asia/Tokyo", "JP"), ("Asia/Seoul", "KR"), ("Asia/Hong_Kong", "HK"), ("Asia/Macau", "HK"), ("Asia/Taipei", "TWN"),
        ("Asia/Shanghai", "CN"), ("Asia/Chongqing", "CN"), ("Asia/Harbin", "CN"), ("Asia/Urumqi", "CN"),
        ("Asia/Kolkata", "IN"), ("Asia/Calcutta", "IN"), ("Asia/Karachi", "IN"), ("Asia/Dhaka", "IN"), ("Asia/Colombo", "IN"),
        ("Asia/Kathmandu", "IN"), ("Asia/Thimphu", "IN"), ("Indian/Maldives", "IN"), ("Asia/Kabul", "IN"),
        ("Asia/Singapore", "SEA"), ("Asia/Kuala_Lumpur", "SEA"), ("Asia/Kuching", "SEA"), ("Asia/Bangkok", "SEA"),
        ("Asia/Ho_Chi_Minh", "SEA"), ("Asia/Saigon", "SEA"), ("Asia/Manila", "SEA"), ("Asia/Jakarta", "SEA"), ("Asia/Makassar", "SEA"),
        ("Asia/Jayapura", "SEA"), ("Asia/Pontianak", "SEA"), ("Asia/Phnom_Penh", "SEA"), ("Asia/Vientiane", "SEA"),
        ("Asia/Yangon", "SEA"), ("Asia/Rangoon", "SEA"), ("Asia/Brunei", "SEA"), ("Asia/Dili", "SEA"),
        ("Asia/Dubai", "ME"), ("Asia/Riyadh", "ME"), ("Asia/Qatar", "ME"), ("Asia/Kuwait", "ME"), ("Asia/Bahrain", "ME"),
        ("Asia/Muscat", "ME"), ("Asia/Aden", "ME"), ("Asia/Jerusalem", "ME"), ("Asia/Tel_Aviv", "ME"), ("Asia/Gaza", "ME"),
        ("Asia/Hebron", "ME"), ("Asia/Amman", "ME"), ("Asia/Beirut", "ME"), ("Asia/Damascus", "ME"), ("Asia/Baghdad", "ME"),
        ("Asia/Tehran", "ME"),
        ("Asia/Almaty", "RU"), ("Asia/Qostanay", "RU"), ("Asia/Aqtobe", "RU"), ("Asia/Aqtau", "RU"), ("Asia/Atyrau", "RU"),
        ("Asia/Oral", "RU"), ("Asia/Qyzylorda", "RU"), ("Asia/Bishkek", "RU"), ("Asia/Dushanbe", "RU"), ("Asia/Ashgabat", "RU"),
        ("Asia/Tashkent", "RU"), ("Asia/Samarkand", "RU"), ("Asia/Yerevan", "RU"), ("Asia/Baku", "RU"), ("Asia/Tbilisi", "RU"),
        ("Asia/Ulaanbaatar", "RU"), ("Asia/Hovd", "RU"), ("Asia/Choibalsan", "RU"),
        ("Asia/Yekaterinburg", "RU"), ("Asia/Omsk", "RU"), ("Asia/Novosibirsk", "RU"), ("Asia/Barnaul", "RU"), ("Asia/Tomsk", "RU"),
        ("Asia/Novokuznetsk", "RU"), ("Asia/Krasnoyarsk", "RU"), ("Asia/Irkutsk", "RU"), ("Asia/Chita", "RU"), ("Asia/Yakutsk", "RU"),
        ("Asia/Khandyga", "RU"), ("Asia/Vladivostok", "RU"), ("Asia/Ust-Nera", "RU"), ("Asia/Magadan", "RU"), ("Asia/Sakhalin", "RU"),
        ("Asia/Srednekolymsk", "RU"), ("Asia/Kamchatka", "RU"), ("Asia/Anadyr", "RU"),
        ("Asia/Nicosia", "EU"), ("Asia/Famagusta", "EU"),
        ("Pacific/Auckland", "OCE"), ("Pacific/Chatham", "OCE"), ("Pacific/Honolulu", "NA"), ("Pacific/Guam", "NA"),
        ("Pacific/Pago_Pago", "NA"), ("Pacific/Saipan", "NA"),
        ("Atlantic/Reykjavik", "EU"), ("Atlantic/Canary", "EU"), ("Atlantic/Madeira", "EU"), ("Atlantic/Azores", "EU"),
        ("Atlantic/Faroe", "EU"), ("Atlantic/Bermuda", "CAM"), ("Atlantic/Cape_Verde", "AF"),
        ("Indian/Mauritius", "AF"), ("Indian/Reunion", "AF"), ("Indian/Mayotte", "AF"), ("Indian/Comoro", "AF"),
        ("Indian/Antananarivo", "AF"), ("Indian/Mahe", "AF"), ("Indian/Christmas", "AUS"), ("Indian/Cocos", "AUS"),
        // continents last
        ("America/", "NA"), ("Canada/", "NA"), ("US/", "NA"), ("Brazil/", "SA"), ("Chile/", "SA"), ("Mexico/", "CAM"),
        ("Europe/", "EU"), ("Africa/", "AF"), ("Australia/", "AUS"), ("Pacific/", "OCE"),
        ("Japan", "JP"), ("ROK", "KR"), ("Hongkong", "HK"), ("PRC", "CN"), ("ROC", "TWN"), ("Singapore", "SEA"), ("NZ", "OCE"),
        ("Israel", "ME"), ("Iran", "ME"), ("Turkey", "EU"), ("Egypt", "AF"), ("Libya", "AF"), ("Cuba", "CAM"), ("Jamaica", "CAM"),
        ("Iceland", "EU"), ("Poland", "EU"), ("Portugal", "EU"), ("Eire", "EU"), ("GB", "EU"), ("W-SU", "RU"),
    };

    /// <summary>Region for an IANA time zone id ("America/Los_Angeles" -> "NA"), or "" for UTC/Etc/unknown.</summary>
    public static string FromTimeZone(string? zone)
    {
        var z = (zone ?? "").Trim();
        if (z.Length == 0 || z.StartsWith("Etc/", StringComparison.Ordinal) || z is "UTC" or "GMT" or "Universal" or "Zulu") return "";
        if (!z.Contains('/') && TimeZoneInfo.TryConvertWindowsIdToIanaId(z, out var iana)) z = iana;
        foreach (var (p, c) in Zones)
            if (p.EndsWith('/') ? z.StartsWith(p, StringComparison.Ordinal) : z == p || z.StartsWith(p + "/", StringComparison.Ordinal)) return c;
        return "";
    }
}
