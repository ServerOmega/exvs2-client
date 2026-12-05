using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Exvs2.CardServer.Protocol;

/// <summary>
/// Turns a game message into JSON with every identifying value replaced by a short hash tag, so captures can be
/// read, diffed and described in the public spec without leaking card secrets, serials, tokens, codes or addresses.
/// </summary>
public static class ProtoRedactor
{
    /// <summary>Field names (the game's schema names) whose values are secrets or identify a person, cabinet or host.</summary>
    public static readonly IReadOnlySet<string> SecretFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "access_code", "chip_id", "pcb_serial", "token", "session_id", "loc_id", "local_ip_address", "uri", "url",
        "account_name", "account_pass", "registration_code", "save_data_url", "lm_ip_addresses", "mucha_country_code",
        "player_name", "partner_name", "loc_name", "loc_nick", "addr0", "addr1", "addr2", "addr3", "tag_name", "name",
        "group_name", "custom_text", "file_name",
    };

    public static JsonObject ToJson(IMessage message) => Walk(message, 0);

    private static string Tag(string s) =>
        s.Length == 0 ? "" : "#" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("exvs2-capture-v1|" + s)).AsSpan(0, 4)).ToLowerInvariant();

    private static JsonObject Walk(IMessage msg, int depth)
    {
        var o = new JsonObject();
        if (depth > 32) return o;
        foreach (var f in msg.Descriptor.Fields.InFieldNumberOrder())
        {
            if (f.IsRepeated)
            {
                var list = (System.Collections.IList)f.Accessor.GetValue(msg);
                if (list.Count == 0) continue;
                var arr = new JsonArray();
                foreach (var item in list) arr.Add(Value(f, item, depth));
                o[f.Name] = arr;
                continue;
            }
            if (!f.Accessor.HasValue(msg)) continue;
            o[f.Name] = Value(f, f.Accessor.GetValue(msg), depth);
        }
        return o;
    }

    private static JsonNode? Value(FieldDescriptor f, object v, int depth) => v switch
    {
        IMessage m => Walk(m, depth + 1),
        string s => SecretFields.Contains(f.Name) ? Tag(s) : s,
        ByteString b => $"<{b.Length} bytes>",
        Enum e => e.ToString(),
        bool b => b,
        float x => x,
        double d => d,
        int i => i,
        uint u => u,
        long l => l,
        ulong ul => ul,
        _ => v.ToString(),
    };
}
