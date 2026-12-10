using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Player;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UniBench.BuildTools
{
    // The CLI injects this editor-only command into its private project copy.
    public static class BenchmarkBuild
    {
        [Serializable]
        private class Request
        {
            public string target = "";
            public string backend = "";
            public string output = "";
            public string receipt = "";
            public bool allocations;
            // Unity's names. Empty keeps the project's setting.
            public string il2cppCompilerConfiguration = "";
            public string il2cppCodeGeneration = "";
            public string managedStrippingLevel = "";
            public string incrementalGc = "";
        }

        [Serializable]
        private class Receipt
        {
            public string unity;
            public string buildGuid;
            public string target;
            public string backend;
            public string[] scenes;
            public bool generatedScene;
            public bool allocations;
            public string[] releaseScripts;
        }

        [CliCommand("unibench_build", "Build the standalone player described by the UniBench request.")]
        public static string Build()
        {
            string path = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "unibench-request.json");
            var r = JsonUtility.FromJson<Request>(File.ReadAllText(path));
            bool windows = r.target == "win-x64";
            if (!windows && r.target != "macos-arm64") throw new ArgumentException("Unsupported target: " + r.target);
            var target = windows ? BuildTarget.StandaloneWindows64 : BuildTarget.StandaloneOSX;
            string implementation = r.backend == "mono" ? "Mono2x" : r.backend;
            var backend = (ScriptingImplementation)Enum.Parse(typeof(ScriptingImplementation), implementation, true);
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, backend);
            // This is the CLI's private copy of the project, so these settings never reach the user's project.
            if (r.il2cppCompilerConfiguration.Length > 0)
                PlayerSettings.SetIl2CppCompilerConfiguration(NamedBuildTarget.Standalone,
                    (Il2CppCompilerConfiguration)Enum.Parse(typeof(Il2CppCompilerConfiguration), r.il2cppCompilerConfiguration));
            if (r.il2cppCodeGeneration.Length > 0)
                PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.Standalone,
                    (Il2CppCodeGeneration)Enum.Parse(typeof(Il2CppCodeGeneration), r.il2cppCodeGeneration));
            if (r.managedStrippingLevel.Length > 0)
                PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Standalone,
                    (ManagedStrippingLevel)Enum.Parse(typeof(ManagedStrippingLevel), r.managedStrippingLevel));
            if (r.incrementalGc.Length > 0) PlayerSettings.gcIncremental = r.incrementalGc == "enabled";
            // Platform extension assemblies are optional per editor installation.
            string module = windows ? "WindowsStandalone" : "OSXStandalone";
            var settings = Type.GetType($"UnityEditor.{module}.UserBuildSettings, UnityEditor.{module}.Extensions", true);
            var architecture = settings.GetProperty("architecture", BindingFlags.Static | BindingFlags.Public);
            architecture.SetValue(null, Enum.Parse(architecture.PropertyType, windows ? "x64" : "ARM64"));

            var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
            bool generated = scenes.Length == 0;
            if (generated)
            {
                string scenePath = AssetDatabase.GenerateUniqueAssetPath("Assets/UniBenchEmpty.unity");
                var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
                if (!EditorSceneManager.SaveScene(scene, scenePath)) throw new IOException("Could not create benchmark scene.");
                scenes = new[] { scenePath };
            }
            var defines = new[] { "UNIBENCH" };
            // An allocation player is a development player, for the profiler's allocation counters. Unity
            // compiles a development player's scripts without optimizations, which can change what they
            // allocate, so the build replaces them with a release compilation before packaging or IL2CPP.
            ReleaseScripts.Prepare(r.allocations ? target : (BuildTarget?)null, defines);
            BuildReport report;
            try
            {
                report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    scenes = scenes, target = target, subtarget = (int)StandaloneBuildSubtarget.Player,
                    locationPathName = r.output, options = r.allocations ? BuildOptions.Development : BuildOptions.None,
                    extraScriptingDefines = defines
                });
            }
            finally { ReleaseScripts.Prepare(null, defines); }
            if (report.summary.result != BuildResult.Succeeded || report.summary.platform != target ||
                ((report.summary.options & BuildOptions.Development) != 0) != r.allocations ||
                PlayerSettings.GetScriptingBackend(NamedBuildTarget.Standalone) != backend)
                throw new InvalidOperationException("Benchmark build failed: " + report.summary.result);
            if (r.allocations && ReleaseScripts.Replaced.Count != ReleaseScripts.Expected.Count)
                throw new InvalidOperationException("The build did not replace every script assembly with its release compilation. Replaced: " +
                    string.Join(", ", ReleaseScripts.Replaced) + ". Compiled: " + string.Join(", ", ReleaseScripts.Expected));
            var receipt = new Receipt { unity = Application.unityVersion, buildGuid = report.summary.guid.ToString(),
                target = r.target, backend = r.backend, scenes = scenes, generatedScene = generated,
                allocations = r.allocations, releaseScripts = ReleaseScripts.Replaced.ToArray() };
            File.WriteAllText(r.receipt, JsonUtility.ToJson(receipt, true));
            return r.output;
        }
    }

    // Compiles the player's scripts as release and swaps them in for the development build's debug
    // compilation. Runs first, so other processors of the script assemblies see the release ones.
    public sealed class ReleaseScripts : IPostBuildPlayerScriptDLLs
    {
        internal static readonly System.Collections.Generic.List<string> Expected = new System.Collections.Generic.List<string>();
        internal static readonly System.Collections.Generic.List<string> Replaced = new System.Collections.Generic.List<string>();
        private static string directory;

        public int callbackOrder => int.MinValue;

        internal static void Prepare(BuildTarget? target, string[] defines)
        {
            directory = null;
            if (target == null) return;
            Expected.Clear();
            Replaced.Clear();
            string output = Path.GetFullPath("Temp/UniBenchReleaseScripts");
            if (Directory.Exists(output)) Directory.Delete(output, true);
            var result = PlayerBuildInterface.CompilePlayerScripts(new ScriptCompilationSettings
            {
                target = target.Value, group = BuildPipeline.GetBuildTargetGroup(target.Value),
                options = ScriptCompilationOptions.None, extraScriptingDefines = defines
            }, output);
            if (result.assemblies == null || result.assemblies.Count == 0)
                throw new InvalidOperationException("Release compilation of the player scripts failed. See the editor log.");
            Expected.AddRange(Directory.GetFiles(output, "*.dll").Select(Path.GetFileName).OrderBy(a => a, StringComparer.Ordinal));
            if (Expected.Count == 0) throw new InvalidOperationException("Release compilation produced no script assemblies.");
            directory = output;
        }

        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            if (directory == null) return;
            foreach (var file in report.GetFiles())
            {
                string name = Path.GetFileName(file.path);
                if (!Expected.Contains(name)) continue;
                File.Copy(Path.Combine(directory, name), file.path, true);
                string symbols = Path.Combine(directory, Path.ChangeExtension(name, ".pdb"));
                if (File.Exists(symbols)) File.Copy(symbols, Path.ChangeExtension(file.path, ".pdb"), true);
                if (!Replaced.Contains(name)) Replaced.Add(name);
            }
            Replaced.Sort(StringComparer.Ordinal);
        }
    }
}
