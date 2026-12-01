using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Onyx.Core.OneC;

namespace Onyx.Core.Vault;

/// <summary>
/// Ответ команды <c>onyx info</c>: все данные записи для ИИ-агента в JSON.
/// Выдаётся только для записей с включённым доступом для ИИ; содержит пароль.
/// </summary>
public static class AgentInfo
{
    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // кириллица как есть
    };

    private static readonly JsonSerializerOptions Ascii = new() { WriteIndented = true }; // не-ASCII → \uXXXX

    /// <summary>Разбирает то, что агент передал команде: ссылку onyx://… или id записи (32 hex / GUID).</summary>
    public static EntryRef? ParseTarget(string? arg)
    {
        arg = arg?.Trim();
        if (string.IsNullOrEmpty(arg)) return null;
        if (OnyxLink.TryParse(arg, out var link)) return link!.Target;
        return EntryRef.TryParseId(arg);
    }

    public static string ToJson(EntrySummary s, string password, IEnumerable<KeyValuePair<string, string>> fields)
    {
        var o = new JsonObject
        {
            ["id"] = s.Id.ToLowerInvariant(),
            ["title"] = s.Title,
            ["group"] = s.GroupPath,
            ["userName"] = s.UserName,
            ["password"] = password,
        };
        if (s.Url.Length > 0) o["url"] = s.Url;
        if (s.HasRdp)
        {
            o["rdp"] = new JsonObject
            {
                ["host"] = s.RdpHost,
                ["port"] = s.RdpPort,
                ["domain"] = s.RdpDomain,
            };
        }
        if (s.OneC is { } t)
        {
            var onec = new JsonObject
            {
                ["kind"] = t.Kind switch { OneCBaseKind.Server => "server", OneCBaseKind.File => "file", _ => "web" },
                ["location"] = t.Location,
            };
            if (s.OneCServer.Length > 0) onec["server"] = s.OneCServer;
            if (s.OneCBase.Length > 0) onec["base"] = s.OneCBase;
            if (s.OneCPath.Length > 0) onec["path"] = s.OneCPath;
            if (s.OneCUrl.Length > 0) onec["url"] = s.OneCUrl;
            if (s.OneCVersion.Length > 0) onec["version"] = s.OneCVersion;
            onec["connectionArgument"] = t.LocationArgument;
            o["onec"] = onec;
        }
        var f = new JsonObject();
        foreach (var kv in fields) f[kv.Key] = kv.Value;
        if (f.Count > 0) o["fields"] = f;
        if (s.Notes.Length > 0) o["notes"] = s.Notes;
        var tags = s.DisplayTags;
        if (tags.Count > 0) o["tags"] = new JsonArray(tags.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
        return o.ToJsonString(Readable);
    }

    /// <summary>Ошибка в том же формате, что и ответ: <c>{"error": "…"}</c>.</summary>
    public static string Error(string message) => new JsonObject { ["error"] = message }.ToJsonString(Readable);

    /// <summary>Перекодирует JSON так, чтобы в нём были только ASCII-символы (для консолей не в UTF-8).</summary>
    public static string ToAscii(string json) => JsonNode.Parse(json)!.ToJsonString(Ascii);
}
