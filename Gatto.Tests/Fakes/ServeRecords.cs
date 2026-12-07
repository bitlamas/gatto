namespace Gatto.Tests.Fakes;

//plants a server record and its log where the manager reads them, so no fixture composes the layout itself
internal static class ServeRecords
{
    internal static string Record(string home, string id) => Path.Combine(home, "servers", id + ".json");

    internal static string Log(string home, string id) => Gatto.Roles.Serve.ServeManager.LogPathFor(home, id);

    internal static string Plant(string home, string id, string json) => Write(Record(home, id), json);

    internal static string PlantLog(string home, string id, string text) => Write(Log(home, id), text);

    //removes every record, for a fixture that stands for one server and replaces it
    internal static void Clear(string home)
    {
        var servers = Path.Combine(home, "servers");
        if (!Directory.Exists(servers)) return;
        foreach (var file in Directory.GetFiles(servers, "*.json")) File.Delete(file);
    }

    private static string Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }
}
