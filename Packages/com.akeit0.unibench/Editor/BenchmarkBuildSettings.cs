using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Profile;
using UnityEngine;

namespace UniBench.Editor
{
    internal sealed class BenchmarkBuildSettings : BuildPlayerProcessor
    {
        [Serializable]
        private sealed class Settings
        {
            public string il2cppCompilerConfiguration;
            public string il2cppCodeGeneration;
            public string managedStrippingLevel;
            public string managedCodeVariant;
            public string incrementalGc;
        }

        [Serializable]
        private sealed class BuildRequest { public string provenanceJson = ""; }

        [Serializable]
        private sealed class ProjectSource
        {
            public string benchmarkCommit;
            public string benchmarkWorktree;
            public string benchmarkChanges;
        }

        public override void PrepareForBuild(BuildPlayerContext context)
        {
            var options = context.BuildPlayerOptions;
            if (options.target != BuildTarget.StandaloneWindows64 && options.target != BuildTarget.StandaloneOSX && options.target != BuildTarget.iOS) return;
            var target = options.target == BuildTarget.iOS ? NamedBuildTarget.iOS : NamedBuildTarget.Standalone;
            var profile = BuildProfile.GetActiveBuildProfile();
            if (options.extraScriptingDefines?.Contains("UNIBENCH") != true &&
                !(EditorUserBuildSettings.activeBuildTarget == options.target && profile?.scriptingDefines?.Contains("UNIBENCH") == true) &&
                !PlayerSettings.GetScriptingDefineSymbols(target).Split(';').Contains("UNIBENCH")) return;

            var backend = PlayerSettings.GetScriptingBackend(target);
            bool il2cpp = backend == ScriptingImplementation.IL2CPP;
            var settings = new Settings
            {
                il2cppCompilerConfiguration = il2cpp ? PlayerSettings.GetIl2CppCompilerConfiguration(target).ToString() : "not-applicable",
                il2cppCodeGeneration = il2cpp ? PlayerSettings.GetIl2CppCodeGeneration(target).ToString() : "not-applicable",
#if UNITY_6000_6_OR_NEWER || UNITY_7000_0_OR_NEWER
                managedCodeVariant = (options.options & BuildOptions.AllowDebugging) != 0
                    ? "Debug" : PlayerSettings.GetManagedCodeVariant(target).ToString(),
#else
                managedCodeVariant = "not-applicable",
#endif
                managedStrippingLevel = PlayerSettings.GetManagedStrippingLevel(target).ToString(),
                incrementalGc = backend.ToString().Equals("CoreCLR", StringComparison.OrdinalIgnoreCase)
                    ? "not-applicable" : (PlayerSettings.gcIncremental ? "enabled" : "disabled")
            };
            string path = Path.GetFullPath("Library/UniBench/build-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonUtility.ToJson(settings));
            context.AddAdditionalPathToStreamingAssets(path, "com.akeit0.unibench/build-settings.json");

            // The CLI stages a copy without .git. Use the snapshot from its original checkout.
            const string request = "unibench-request.json";
            string source = File.Exists(request) ? JsonUtility.FromJson<BuildRequest>(File.ReadAllText(request)).provenanceJson : "";
            if (string.IsNullOrEmpty(source))
            {
                var checkout = UniBench.Build.SourceCheckout.ReadState(Path.GetFullPath("."));
                source = JsonUtility.ToJson(new ProjectSource
                    { benchmarkCommit = checkout.Commit, benchmarkWorktree = checkout.Worktree, benchmarkChanges = checkout.Changes });
            }
            string sourcePath = Path.Combine(Path.GetDirectoryName(path), "provenance.json");
            File.WriteAllText(sourcePath, source);
            context.AddAdditionalPathToStreamingAssets(sourcePath, "com.akeit0.unibench/provenance.json");
        }
    }
}
