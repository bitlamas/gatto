using System.Text;
using System.Text.Json;
using Gatto.Core.Session;

namespace Gatto.Roles.Serve;

//the formatter behind serve start --detach --json, one object whose every key is always present
public static class ServeStartJson
{
    //a start that failed holds null port and pid, and error is the failure's fact row in the words a person sees
    public static string Build(string? model, bool started, int? port, int? pid, string? error)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            if (model is not null) w.WriteString("model", model);
            else w.WriteNull("model");
            w.WriteBoolean("started", started);
            if (port is int p) w.WriteNumber("port", p);
            else w.WriteNull("port");
            if (pid is int id) w.WriteNumber("pid", id);
            else w.WriteNull("pid");
            if (error is not null) w.WriteString("error", error);
            else w.WriteNull("error");
            w.WriteNumber("schema_version", SessionStore.SchemaVersion);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
