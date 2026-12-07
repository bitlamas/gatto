using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gatto.Core.Client;
using Gatto.Core.Session;

namespace Gatto.Roles.Serve;

//the formatter behind serve status --json. offload, fallback or OOM fields stay out (the probe reports none of them)
public static class ServeStatusJson
{
    //one server. null loaded means the probe got nothing, null matchesModel means it couldn't be worked out, null device means the log named no card
    public sealed record Server(LoadedModel? Loaded, string ModelId, bool? MatchesModel, int Port, int Pid, string? Device, ServerState State);

    //the one JSON object serve status --json prints, every server in the records' order and one schema version at the top. nothing served is an empty array
    public static string Build(IReadOnlyList<Server> servers)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartArray("servers");
            foreach (var s in servers)
            {
                w.WriteStartObject();
                WriteServer(w, s.Loaded, s.ModelId, s.MatchesModel);
                w.WriteNumber("port", s.Port);
                w.WriteNumber("pid", s.Pid);
                if (s.Device is { } device) w.WriteString("device", device);
                else w.WriteNull("device");
                w.WriteString("state", s.State switch { ServerState.Up => "up", ServerState.Loading => "loading", _ => "dead" });
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("schema_version", SessionStore.SchemaVersion);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteServer(Utf8JsonWriter w, LoadedModel? loaded, string? modelId, bool? matchesModel)
    {
        //a server that answers without naming its weights writes null, same shape as no server answering
        if (loaded?.ModelPath is { Length: > 0 } path) w.WriteString("model_path", path);
        else w.WriteNull("model_path");

        if (loaded?.NCtx is int nCtx) w.WriteNumber("n_ctx", nCtx);
        else w.WriteNull("n_ctx");

        if (modelId is not null) w.WriteString("model_id", modelId);
        else w.WriteNull("model_id");

        if (matchesModel is bool m) w.WriteBoolean("matches_model", m);
        else w.WriteNull("matches_model");

        //omit quant when it doesn't parse, these other fields always appear, with null. the quant rule lives in QuantToken, Core can't reach Roles and a second copy drifts
        var quant = loaded?.ModelPath is { Length: > 0 } qp
            ? Gatto.Core.Acquire.QuantToken.Of(qp) : null;
        if (quant is not null) w.WriteString("quant", quant);
    }
}
