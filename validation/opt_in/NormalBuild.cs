using System;
using System.IO;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class NormalBuild
{
    [CliCommand("verify_normal_build", "Build the opt-in test's ordinary release player.")]
    public static string Build()
    {
        const string scene = "Assets/Game.unity";
        if (!EditorSceneManager.SaveScene(EditorSceneManager.NewScene(NewSceneSetup.EmptyScene), scene))
            throw new IOException("Could not save the test scene.");
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(scene, true) };
        PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
        AssetDatabase.SaveAssets();
        bool windows = Application.platform == RuntimePlatform.WindowsEditor;
        string output = Path.GetFullPath(Path.Combine(Application.dataPath, "../../normal", windows ? "Game.exe" : "Game.app"));
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            target = windows ? BuildTarget.StandaloneWindows64 : BuildTarget.StandaloneOSX,
            scenes = new[] { scene }, locationPathName = output, options = BuildOptions.None
        });
        if (report.summary.result != BuildResult.Succeeded) throw new Exception("Normal build failed.");
        return output;
    }
}
