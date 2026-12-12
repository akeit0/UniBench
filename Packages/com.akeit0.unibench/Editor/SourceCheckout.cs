#nullable disable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace UniBench.Build
{
    // Called on the original project before staging, or by Unity for a direct player build.
    internal static class SourceCheckout
    {
        // Hash the Git patch and non-ignored untracked file contents. An empty hash indicates
        // a clean checkout or a change set that could not be fingerprinted.
        internal static (string Commit, string Worktree, string Changes) ReadState(string directory) =>
            ReadState(directory, out _, out _);

        internal static (string Commit, string Worktree, string Changes) ReadState(string directory, out byte[] patch, out string[] untracked)
        {
            patch = null;
            untracked = null;
            // A generated project in an ignored output directory has no source at the enclosing HEAD.
            if (Git(directory, "check-ignore -- .") != null && string.IsNullOrEmpty(Git(directory, "ls-files --cached -- .")))
                return ("", "unknown", "");
            string head = Git(directory, "rev-parse --verify HEAD");
            string status = Git(directory, "status --porcelain=v1 --untracked-files=normal --ignore-submodules=none");
            string worktree = status == null ? "unknown" : status.Length == 0 ? "clean" : "dirty";
            if (worktree == "dirty")
            {
                patch = GitBytes(directory, "diff --binary --no-color --no-ext-diff --no-textconv --no-relative --ignore-submodules=none --submodule=short HEAD");
                untracked = UntrackedFiles(directory);
            }
            string changes = patch == null || untracked == null ? "" : ChangeHash(directory, patch, untracked);
            return (head?.Trim() ?? "", worktree, changes);
        }

        // Untracked, non-ignored files relative to the repository root, in ordinal order.
        private static string[] UntrackedFiles(string directory)
        {
            byte[] list = GitBytes(directory, "ls-files --others --exclude-standard -z --full-name -- :/");
            if (list == null) return null;
            return Encoding.UTF8.GetString(list).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries)
                .OrderBy(p => p, StringComparer.Ordinal).ToArray();
        }

        internal static string Root(string directory) => Git(directory, "rev-parse --show-toplevel")?.Trim();

        private static string ChangeHash(string directory, byte[] patch, string[] untracked)
        {
            string root = Root(directory);
            if (string.IsNullOrEmpty(root)) return "";
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = SHA256.Create();
            hash.AppendData(patch);
            hash.AppendData(Encoding.UTF8.GetBytes("\0untracked\0"));
            foreach (string path in untracked)
            {
                string full = Path.Combine(root, path);
                try
                {
                    // Git records a symlink as a link, while OpenRead would follow it outside the checkout.
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return "";
                    using var stream = File.OpenRead(full);
                    string content = Hex(file.ComputeHash(stream));
                    hash.AppendData(Encoding.UTF8.GetBytes(path + "\0" + content + "\n"));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return ""; }
            }
            // The parent patch describes a modified submodule only as "-dirty". Include the
            // checked-out revision and the contents of each initialized submodule recursively.
            var index = Git(root, "ls-files --stage -z");
            if (index == null) return "";
            foreach (string entry in index.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!entry.StartsWith("160000 ", StringComparison.Ordinal)) continue;
                string path = entry.Substring(entry.IndexOf('\t') + 1);
                string submodule = Path.Combine(root, path);
                string git = Path.Combine(submodule, ".git");
                if (!File.Exists(git) && !Directory.Exists(git)) continue;
                if (Git(submodule, "rev-parse --show-prefix")?.TrimEnd('\r', '\n') != "") return "";
                var state = ReadState(submodule);
                if (state.Commit.Length == 0 || state.Worktree == "unknown" ||
                    (state.Worktree == "dirty" && state.Changes.Length == 0)) return "";
                if (state.Worktree == "dirty")
                    hash.AppendData(Encoding.UTF8.GetBytes("\0submodule\0" + path + "\0" + state.Commit + "\0" + state.Changes + "\n"));
            }
            return "sha256:" + Hex(hash.GetHashAndReset());
        }

        private static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) text.Append(b.ToString("x2"));
            return text.ToString();
        }

        private static string Git(string directory, string arguments)
        {
            byte[] output = GitBytes(directory, arguments);
            return output == null ? null : Encoding.UTF8.GetString(output);
        }

        private static byte[] GitBytes(string directory, string arguments)
        {
            var start = new ProcessStartInfo("git", "--no-optional-locks " + arguments)
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            // A caller may itself be a Git hook in a different repository.
            foreach (string key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
                start.EnvironmentVariables.Remove(key);
            try
            {
                using (var process = Process.Start(start))
                using (var buffer = new MemoryStream())
                {
                    var output = process.StandardOutput.BaseStream.CopyToAsync(buffer);
                    var errors = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(10000))
                    {
                        process.Kill();
                        return null;
                    }
                    Task.WaitAll(output, errors);
                    return process.ExitCode == 0 ? buffer.ToArray() : null;
                }
            }
            catch (Exception e) when (e is Win32Exception || e is IOException || e is InvalidOperationException)
            {
                return null;
            }
        }
    }
}
