using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UniBench.Cli;

internal static class RunArchive
{
    // Publish each completed trial once. Case and player definitions are shared within a run.
    internal static void Header<T>(string path, T run)
    {
        var header = JsonSerializer.SerializeToNode(run, Program.Json)!.AsObject();
        header.Remove("trials");
        Directory.CreateDirectory(path + ".trials");
        Program.Save(path, header);
    }

    internal static SteadyRun Record(string path, SteadyRun run, SteadyLaunch trial)
    {
        if (run.Metric == Steady.PendingMetric && trial.Error == null)
        {
            run = run with { Metric = Steady.MetricFor(trial.Data!.cases.Single().kind) };
            Header(path, run);
        }
        Append(path, trial.Index, trial);
        // The numbered record has been published. Keep the transport payload only for failed launches.
        if (trial.Error == null)
            File.Delete(Path.Combine(Path.GetDirectoryName(path)!, $"request-{trial.Index:D4}.json.result"));
        return run;
    }

    internal static void Append<T>(string path, int index, T trial)
    {
        string directory = path + ".trials";
        var record = JsonSerializer.SerializeToNode(trial, Program.Json)!.AsObject();
        var data = record["data"] as JsonObject ?? record;
        if (data["player"] != null)
        {
            var definition = new JsonObject();
            foreach (var name in new[] { "player", "cases" })
                if (data.Remove(name, out var value)) definition.Add(name, value);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(definition);
            string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            string context = Path.Combine(directory, digest + ".context");
            if (!File.Exists(context))
            {
                File.WriteAllBytes(context + ".tmp", bytes);
                File.Move(context + ".tmp", context);
            }
            data.Add("definition", digest);
        }
        string file = Path.Combine(directory, $"{index:D8}.json");
        File.WriteAllText(file + ".tmp", record.ToJsonString());
        File.Move(file + ".tmp", file);
    }

    internal static JsonDocument Open(string path)
    {
        var strict = new JsonDocumentOptions { AllowDuplicateProperties = false };
        var header = JsonDocument.Parse(File.ReadAllBytes(path), strict);
        var (type, schema) = FileFormat.Header(header.RootElement);
        if (type is not (FileFormat.StartupRun or FileFormat.SteadyRun)) return header;
        using (header)
        {
            FileFormat.Check(type, schema, type, path);
            var run = JsonObject.Create(header.RootElement)!;
            if (run.ContainsKey("trials")) throw new InvalidDataException("Unexpected embedded trials: " + path);
            var trials = new JsonArray();
            string directory = path + ".trials";
            var definitions = new Dictionary<string, JsonObject>();
            foreach (string file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            {
                if (Path.GetFileName(file) != $"{trials.Count + 1:D8}.json")
                    throw new InvalidDataException("Invalid trial sequence: " + file);
                var record = JsonNode.Parse(File.ReadAllBytes(file), documentOptions: strict)!.AsObject();
                var data = record["data"] as JsonObject ?? record;
                if (data.Remove("definition", out var reference))
                {
                    string id = (string?)reference ?? "";
                    if (id.Length != 64 || !id.All(char.IsAsciiHexDigitLower))
                        throw new InvalidDataException("Invalid trial definition: " + file);
                    if (!definitions.TryGetValue(id, out var definition))
                    {
                        byte[] bytes = File.ReadAllBytes(Path.Combine(directory, id + ".context"));
                        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != id)
                            throw new InvalidDataException("Trial definition checksum mismatch: " + file);
                        definitions[id] = definition = JsonNode.Parse(bytes, documentOptions: strict)!.AsObject();
                    }
                    foreach (var property in definition) data.Add(property.Key, property.Value?.DeepClone());
                }
                else if (data["player"] != null || data.ContainsKey("cases"))
                    throw new InvalidDataException("Unexpected embedded trial definition: " + file);
                trials.Add(record);
            }
            run.Add("trials", trials);
            return JsonSerializer.SerializeToDocument(run);
        }
    }
}
