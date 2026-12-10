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
            public string incrementalGc;
        }

        public override void PrepareForBuild(BuildPlayerContext context)
        {
            var options = context.BuildPlayerOptions;
            if (options.target != BuildTarget.StandaloneWindows64 && options.target != BuildTarget.StandaloneOSX) return;
            var target = NamedBuildTarget.Standalone;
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
                managedStrippingLevel = PlayerSettings.GetManagedStrippingLevel(target).ToString(),
                incrementalGc = backend.ToString().Equals("CoreCLR", StringComparison.OrdinalIgnoreCase)
                    ? "not-applicable" : (PlayerSettings.gcIncremental ? "enabled" : "disabled")
            };
            string path = Path.GetFullPath("Library/UniBench/build-settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, JsonUtility.ToJson(settings));
            context.AddAdditionalPathToStreamingAssets(path, "com.akeit0.unibench/build-settings.json");
        }
    }
}
