using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace UniBench.Cli;

internal static class ProjectStage
{
    internal const string Runtime = "com.akeit0.unibench";
    internal const string Pipeline = "com.unity.pipeline";
    internal static readonly string[] Inputs = ["Assets", "Packages", "ProjectSettings"];

    internal static JsonObject ReadObject(string path) =>
        JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException($"Invalid JSON in {path}");

    internal static IEnumerable<string> InputDirectories(string project)
    {
        foreach (string name in Inputs) yield return Path.Combine(project, name);
        string packages = Path.Combine(project, "Packages");
        foreach (var (_, value) in ReadObject(Path.Combine(packages, "manifest.json"))["dependencies"]!.AsObject())
        {
            string spec = value!.GetValue<string>();
            if (spec.StartsWith("file:", StringComparison.Ordinal))
                yield return Path.GetFullPath(spec[5..], packages);
        }
    }

    // The staging tree contains regular files. Relative names keep the digest independent of the cache path.
    internal static string Fingerprint(string project, CancellationToken cancel)
    {
        var files = InputDirectories(project).SelectMany(path => File.Exists(path) ? new[] { path } :
            Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)).Distinct(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(project, path).Replace('\\', '/')).Order(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string path in files)
        {
            cancel.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(path + "\0"));
            using var stream = File.OpenRead(Path.Combine(project, path));
            hash.AppendData(SHA256.HashData(stream));
        }
        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string Create(string source, string scratch, string version, bool overridePin, CancellationToken cancel)
    {
        string project = Path.Combine(scratch, "Project");
        foreach (string name in Inputs)
            CopyTree(Path.Combine(source, name), Path.Combine(project, name), [], cancel);
        string packages = Path.Combine(project, "Packages");
        string manifestPath = Path.Combine(packages, "manifest.json");
        string lockPath = Path.Combine(packages, "packages-lock.json");
        var manifest = ReadObject(manifestPath);
        var dependencies = manifest["dependencies"]!.AsObject();
        var lockFile = File.Exists(lockPath) ? ReadObject(lockPath) : null;
        // A Unity file: dependency is relative to Packages/, including paths outside the project.
        foreach (var (key, value) in dependencies.ToArray())
        {
            string spec = value!.GetValue<string>();
            if (!spec.StartsWith("file:", StringComparison.Ordinal)) continue;
            string local = Path.GetFullPath(spec[5..], Path.Combine(source, "Packages"));
            string relative = Path.GetRelativePath(source, local).Replace('\\', '/');
            string copy;
            if (File.Exists(local))
            {
                // UPM can keep an extracted tarball in Library/PackageCache. Give
                // changed archive contents a new file: dependency even at the same source path.
                using var archive = File.OpenRead(local);
                string digest = Convert.ToHexStringLower(SHA256.HashData(archive));
                copy = Path.Combine(scratch, "Archives", digest, Path.GetFileName(local));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                if (!File.Exists(copy)) File.Copy(local, copy);
            }
            else if (Inputs.Any(name => relative.StartsWith(name + "/", StringComparison.Ordinal)))
                copy = Path.Combine(project, relative);
            else
            {
                string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
                copy = Path.Combine(scratch, "LocalPackages", id, Path.GetFileName(local));
                CopyTree(local, copy, [], cancel);
            }
            string updated = "file:" + Path.GetRelativePath(packages, copy).Replace('\\', '/');
            dependencies[key] = updated;
            if (lockFile?["dependencies"]?[key] is JsonObject entry) entry["version"] = updated;
        }
        Program.Save(manifestPath, manifest);
        if (lockFile != null) Program.Save(lockPath, lockFile);
        var embedded = Directory.EnumerateDirectories(packages)
            .Select(d => Path.Combine(d, "package.json")).Where(File.Exists)
            .Select(f => (string?)ReadObject(f)["name"]).ToHashSet(StringComparer.Ordinal);
        bool HasRuntime(string id) => embedded.Contains(id) || dependencies.ContainsKey(id) || lockFile?["dependencies"]?[id] != null;
        if (!HasRuntime(Runtime))
            CopyTree(Path.Combine(AppContext.BaseDirectory, "RuntimePackage"), Path.Combine(packages, Runtime), [], cancel);

        if (overridePin) File.WriteAllText(Path.Combine(project, "ProjectSettings", "ProjectVersion.txt"), $"m_EditorVersion: {version}\n");
        string assets = Path.Combine(project, "Assets");
        string helper = Path.Combine(assets, "UniBenchBuild");
        for (int i = 1; Path.Exists(helper) || File.Exists(helper + ".meta"); i++)
            helper = Path.Combine(assets, $"UniBenchBuild_{i}");
        string editor = Path.Combine(helper, "Editor");
        Directory.CreateDirectory(editor);
        using var code = Assembly.GetExecutingAssembly().GetManifestResourceStream("UniBench.BenchmarkBuild.cs")!;
        using var file = File.Create(Path.Combine(editor, "BenchmarkBuild.cs"));
        code.CopyTo(file);
        // An explicit editor-only assembly also works when Assets/ has a project-wide asmdef.
        File.WriteAllText(Path.Combine(editor, "UniBench.BuildTools.asmdef"),
            """{"name":"UniBench.PrivateBuildTools","includePlatforms":["Editor"],"references":["Unity.Pipeline.Attributes"]}""");
        return project;
    }

    private static void CopyTree(string source, string dest, HashSet<string> ancestors, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var dir = new DirectoryInfo(source);
        string resolved = dir.ResolveLinkTarget(true)?.FullName ?? dir.FullName;
        if (BuildWorkspace.Contains(resolved, dest))
            throw new IOException("The build workspace overlaps a staged input: " + resolved);
        if (!ancestors.Add(resolved)) throw new IOException("Directory link cycle at " + source);
        Directory.CreateDirectory(dest);
        foreach (var item in new DirectoryInfo(resolved).EnumerateFileSystemInfos())
        {
            cancel.ThrowIfCancellationRequested();
            if (item.Name is ".git" or ".svn") continue;
            string path = Path.Combine(dest, item.Name);
            if (item is DirectoryInfo) CopyTree(item.FullName, path, ancestors, cancel);
            else
            {
                File.Copy(item.ResolveLinkTarget(true)?.FullName ?? item.FullName, path);
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            }
        }
        ancestors.Remove(resolved);
    }
}
