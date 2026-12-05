using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Exvs2.CardServer.Protocol;

/// <summary>
/// The game's schema is proto2 and the cab refuses a reply that is missing a <c>required</c> field
/// (docs/spec/GAME-PROTOCOL.md §2). C# only writes a proto2 field once it has been set, so before a reply goes out
/// every unset required field is set to its schema default, recursively through set sub-messages and lists.
/// Optional fields are left alone: leaving one out can mean something to the cab (for example no room tag).
/// </summary>
public static class ProtoRequired
{
    public static T Fill<T>(T message) where T : IMessage
    {
        FillMessage(message, depth: 0);
        return message;
    }

    private static void FillMessage(IMessage msg, int depth)
    {
        if (depth > 32) throw new InvalidOperationException("Schema nesting deeper than expected.");
        foreach (var field in msg.Descriptor.Fields.InFieldNumberOrder())
        {
            if (field.IsRepeated)
            {
                if (field.FieldType == FieldType.Message && !field.IsMap)
                    foreach (var item in (System.Collections.IList)field.Accessor.GetValue(msg))
                        FillMessage((IMessage)item, depth + 1);
                continue;
            }

            bool has = field.Accessor.HasValue(msg);
            if (field.FieldType == FieldType.Message || field.FieldType == FieldType.Group)
            {
                if (has) FillMessage((IMessage)field.Accessor.GetValue(msg), depth + 1);
                else if (field.IsRequired)
                {
                    var child = field.MessageType.Parser.ParseFrom(ByteString.Empty);
                    FillMessage(child, depth + 1);
                    field.Accessor.SetValue(msg, child);
                }
                continue;
            }

            if (!has && field.IsRequired)
                field.Accessor.SetValue(msg, field.Accessor.GetValue(msg)); // the getter returns the schema default
        }
    }

    /// <summary>Names of required fields that are still unset (empty when the message is complete). For tests and logs.</summary>
    public static IReadOnlyList<string> Missing(IMessage message)
    {
        var list = new List<string>();
        Walk(message, message.Descriptor.Name, list, 0);
        return list;
    }

    private static void Walk(IMessage msg, string path, List<string> list, int depth)
    {
        if (depth > 32) return;
        foreach (var field in msg.Descriptor.Fields.InFieldNumberOrder())
        {
            if (field.IsRepeated)
            {
                if (field.FieldType == FieldType.Message && !field.IsMap)
                {
                    int i = 0;
                    foreach (var item in (System.Collections.IList)field.Accessor.GetValue(msg))
                        Walk((IMessage)item, $"{path}.{field.Name}[{i++}]", list, depth + 1);
                }
                continue;
            }
            bool has = field.Accessor.HasValue(msg);
            if (!has && field.IsRequired) list.Add($"{path}.{field.Name}");
            if (has && field.FieldType == FieldType.Message)
                Walk((IMessage)field.Accessor.GetValue(msg), $"{path}.{field.Name}", list, depth + 1);
        }
    }
}
