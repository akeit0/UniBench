using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace UniBench.Editor
{
    // Window > UniBench > Editor Bench: runs selected batch cases in this Editor and shows a table in the style
    // of the CLI's report. For numbers to keep, build a player with the CLI.
    internal sealed class EditorBenchWindow : EditorWindow
    {
        [SerializeField] private List<string> caseIds = new List<string>();
        [SerializeField] private List<string> skipped = new List<string>();
        [SerializeField] private List<string> selected = new List<string>();
        [SerializeField] private string report = "";
        [SerializeField] private string filter = "";
        [SerializeField] private bool quick = true;
        [SerializeField] private string catalogError = "";
        private Vector2 caseScroll, resultScroll;

        [MenuItem("Window/UniBench/Editor Bench")]
        private static void Open() => GetWindow<EditorBenchWindow>("Editor Bench").Refresh();

        private void Refresh()
        {
            catalogError = "";
            caseIds.Clear();
            skipped.Clear();
            try
            {
                foreach (var info in EditorBench.Cases(EditorBench.Catalog()))
                    (info.kind == "batch" ? caseIds : skipped).Add(info.id);
            }
            catch (Exception error) { catalogError = error.Message; }
            selected.RemoveAll(id => !caseIds.Contains(id));
        }

        private void OnGUI()
        {
            bool release = CompilationPipeline.codeOptimization == CodeOptimization.Release;
            EditorGUILayout.HelpBox("Cases run in this Editor process, one after another, on the Editor's scripting runtime" +
                (release ? "." : " with scripts compiled for debugging, which can be several times slower than a player.") +
                " Use the numbers to check code while it changes. For numbers to keep or compare, run a release player with the UniBench CLI.",
                release ? MessageType.Info : MessageType.Warning);
            if (!release && GUILayout.Button("Compile scripts with optimizations (Release mode)"))
                CompilationPipeline.codeOptimization = CodeOptimization.Release;

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Refresh cases", GUILayout.Width(110))) Refresh();
                filter = EditorGUILayout.TextField(new GUIContent("Filter", "Case-sensitive pattern. * matches any characters and ? matches one."), filter);
                if (GUILayout.Button("Select matching", GUILayout.Width(110)))
                    selected = caseIds.Where(Matches).ToList();
                if (GUILayout.Button("None", GUILayout.Width(50))) selected.Clear();
            }
            if (catalogError.Length > 0) EditorGUILayout.HelpBox(catalogError, MessageType.Error);
            caseScroll = EditorGUILayout.BeginScrollView(caseScroll, GUILayout.MaxHeight(200));
            foreach (string id in caseIds.Where(Matches))
            {
                bool on = selected.Contains(id);
                if (EditorGUILayout.ToggleLeft(id, on) != on)
                {
                    if (on) selected.Remove(id);
                    else selected.Add(id);
                }
            }
            if (skipped.Count > 0)
                EditorGUILayout.LabelField($"{skipped.Count} frame and operation cases run in players only.", EditorStyles.miniLabel);
            EditorGUILayout.EndScrollView();

            using (new EditorGUILayout.HorizontalScope())
            {
                quick = EditorGUILayout.ToggleLeft("Quick (5 batches after a short warmup)", quick, GUILayout.Width(260));
                using (new EditorGUI.DisabledScope(selected.Count == 0 || EditorApplication.isPlayingOrWillChangePlaymode))
                    if (GUILayout.Button($"Run {selected.Count} cases")) RunSelected();
                using (new EditorGUI.DisabledScope(report.Length == 0))
                    if (GUILayout.Button("Copy Markdown", GUILayout.Width(110))) EditorGUIUtility.systemCopyBuffer = report;
            }
            resultScroll = EditorGUILayout.BeginScrollView(resultScroll);
            EditorGUILayout.TextArea(report, GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private bool Matches(string id) => filter.Length == 0 || CaseFilter.Matches(filter, id);

        private void RunSelected()
        {
            var profile = quick
                ? new SteadyProfile { warmupBatches = 6, warmupMs = 100, measuredBatches = 5 }
                : new SteadyProfile();
            var ids = caseIds.Where(selected.Contains).ToList();
            var results = new StringBuilder();
            try
            {
                var suite = EditorBench.Catalog();
                for (int i = 0; i < ids.Count; i++)
                {
                    if (EditorUtility.DisplayCancelableProgressBar("UniBench Editor Bench", ids[i], (float)i / ids.Count)) break;
                    var data = EditorBench.Run(suite, ids[i], profile);
                    if (results.Length == 0)
                    {
                        var player = data.player;
                        results.AppendLine($"Unity {player.unity} Editor, {player.cpu}, C# optimizations {(player.scripts == "release" ? "on" : "off")}");
                        results.AppendLine();
                        results.AppendLine("| Case | Median (ns/unit) | Unit | Warmup |");
                        results.AppendLine("|---|---:|---|---|");
                    }
                    var item = data.cases[0];
                    double median = data.MeasuredTimes().Median;
                    results.AppendLine(FormattableString.Invariant($"| {Escape(item.id)} | {median:F3} | {Escape(item.unit)} | {(data.unstable ? "unstable" : "stable")} |"));
                }
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                EditorUtility.DisplayDialog("UniBench Editor Bench", error.Message, "OK");
            }
            finally { EditorUtility.ClearProgressBar(); }
            report = results.ToString();
        }

        private static string Escape(string value) => value.Replace("|", "\\|").Replace("\n", " ").Replace("\r", " ");
    }
}
