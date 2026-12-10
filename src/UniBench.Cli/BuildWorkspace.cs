using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UniBench.Cli;

// Only Library survives a completed build. Keep the staged project's absolute path stable
// because Unity and its native build tools also cache paths inside Library.
internal sealed class BuildWorkspace : IDisposable
{
    internal string Scratch { get; }
    internal string? Entry { get; }
    internal string Status { get; private set; }
    private readonly FileStream? lease;

    private BuildWorkspace(string scratch, string? entry, FileStream? lease)
    {
        Scratch = scratch;
        Entry = entry;
        this.lease = lease;
        Status = entry == null ? "disabled" : "cold";
    }

    internal static bool Contains(string directory, string path)
    {
        string relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static async Task<BuildWorkspace> Open(Diagnosis info, string backend, string output,
        string? cacheRoot, bool disabled, CancellationToken cancel)
    {
        var inputs = ProjectStage.InputDirectories(info.Project).ToArray();
        if (inputs.Any(input => Contains(input, output)))
            throw new ArgumentException("Choose a player output directory outside the project's staged inputs.");
        if (disabled) return new(Directory.CreateTempSubdirectory("unibench-").FullName, null, null);
        string project = Path.TrimEndingDirectorySeparator(info.Project);
        if (OperatingSystem.IsWindows()) project = project.ToUpperInvariant();
        string identity = JsonSerializer.Serialize(new[] { project, info.SelectedEditor, info.Target, backend });
        string key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32];
        cacheRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UniBench");
        string entry = Path.GetFullPath(Path.Combine(cacheRoot, "library-v1", key));
        if (inputs.Any(input => Contains(input, entry)) ||
            Contains(entry, info.Project) || Contains(entry, output) || Contains(output, entry))
            throw new ArgumentException("Keep the build cache outside project inputs and separate from the player output.");
        Directory.CreateDirectory(entry);
        FileStream lease;
        bool announced = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                lease = new FileStream(Path.Combine(entry, "build.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException e) when (IsLockContention(e))
            {
                if (!announced) Console.Error.WriteLine("Waiting for the build cache: " + entry);
                announced = true;
                await Task.Delay(500, cancel);
            }
        }
        var workspace = new BuildWorkspace(Path.Combine(entry, "work"), entry, lease);
        try
        {
            // A killed build may leave a partial Library in work. Only a successfully
            // published Library at the entry root is eligible for the next build.
            if (Directory.Exists(workspace.Scratch))
            {
                string editorLock = Path.Combine(workspace.Scratch, "Project", "Temp", "UnityLockfile");
                // A forcibly terminated host can leave a Unity Editor using this project.
                if (File.Exists(editorLock))
                {
                    try { using var probe = File.Open(editorLock, FileMode.Open, FileAccess.Read, FileShare.None); }
                    catch (IOException e) when (IsLockContention(e))
                    { throw new IOException("Unity is still using the interrupted build workspace: " + workspace.Scratch, e); }
                }
                Directory.Delete(workspace.Scratch, recursive: true);
            }
            string staged = Path.Combine(workspace.Scratch, "Project");
            Directory.CreateDirectory(staged);
            string saved = Path.Combine(entry, "Library");
            if (Directory.Exists(saved))
            {
                await MoveLibrary(saved, Path.Combine(staged, "Library"), cancel);
                workspace.Status = "reused";
            }
            return workspace;
        }
        catch { lease.Dispose(); throw; }
    }

    private static bool IsLockContention(IOException error) => OperatingSystem.IsWindows()
        ? (error.HResult & 0xffff) is 32 or 33
        : (error.HResult & 0xffff) is 11 or 35;

    private static async Task MoveLibrary(string source, string destination, CancellationToken cancel)
    {
        // On Windows even a short-lived indexer or scanner handle can prevent a directory rename.
        for (int attempt = 0; ; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            try { Directory.Move(source, destination); return; }
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 5 &&
                e is IOException or UnauthorizedAccessException && (e.HResult & 0xffff) is 5 or 32 or 33)
            { await Task.Delay(100 << attempt, cancel); }
        }
    }

    internal async Task PublishLibrary(CancellationToken cancel)
    {
        if (Entry != null)
            await MoveLibrary(Path.Combine(Scratch, "Project", "Library"), Path.Combine(Entry, "Library"), cancel);
    }

    // Best effort after a failed build. Never replaces the build's own error.
    internal void KeepLibraryAfterFailure()
    {
        if (Entry == null) return;
        string library = Path.Combine(Scratch, "Project", "Library");
        string editorLock = Path.Combine(Scratch, "Project", "Temp", "UnityLockfile");
        try
        {
            if (!Directory.Exists(library)) return;
            // Unity still holding the project means the import may be mid-write.
            if (File.Exists(editorLock))
                using (File.Open(editorLock, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            Directory.Move(library, Path.Combine(Entry, "Library"));
            Status += ", kept after failure";
            Console.Error.WriteLine("Kept the Unity Library cache from the failed build: " + Entry);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not keep the Unity Library cache: {e.Message}");
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(Scratch, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine($"Could not clean staged project {Scratch}: {e.Message}"); }
        finally { lease?.Dispose(); }
    }
}
