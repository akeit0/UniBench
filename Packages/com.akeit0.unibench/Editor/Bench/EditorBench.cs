using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UniBench.Editor
{
    // Runs batch cases in this Editor process, without building a player. The measurement is the player's
    // own code: calibration, warmup, the empty harness and the measured batches. Every case runs once, in
    // this process, after the cases before it, under the Editor's scripting runtime and compilation mode.
    // The numbers check code while it changes. They are not a release player's, and the CLI does not
    // compare them with players.
    internal static class EditorBench
    {
        internal const string RequestVariable = "UNIBENCH_EDITOR_REQUEST";

        internal static BenchmarkSuite Catalog() => BenchmarkSuite.InEditorBenchmark(BenchmarkSuite.Build);

        internal static IEnumerable<CaseInfo> Cases(BenchmarkSuite suite) => suite.Cases.Select(c => c.Info);

        // One launch of one batch case, recorded in the player's response format.
        internal static BatchResponse Run(BenchmarkSuite suite, string caseId, SteadyProfile profile, string token = "") =>
            BenchmarkSuite.InEditorBenchmark(() => Measure(suite, caseId, profile, token));

        private static BatchResponse Measure(BenchmarkSuite suite, string caseId, SteadyProfile profile, string token)
        {
            var response = new BatchResponse { protocol = SteadyRequest.Version, token = token };
            StartupProbe.DescribePlayer(response.player);
            var benchmark = suite.Find(caseId);
            if (!(benchmark is IBatchBenchmark batch))
                throw new InvalidOperationException($"{caseId} is a {benchmark.Info.kind} case. Frame and operation cases run in players, where the player loop is the game's own.");
            response.cases.Add(benchmark.Info);
            response.frequency = Stopwatch.Frequency;
            SteadyRunner.MeasureLaunch(batch, profile, response);
            return response;
        }

        // The CLI's selection rules. The CLI checks the result against the catalog.
        private static (string[] Run, string[] Skipped) Select(List<CaseInfo> catalog, EditorBenchRequest request)
        {
            var selected = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string id in request.ids)
            {
                var item = catalog.FirstOrDefault(c => c.id == id) ?? throw new ArgumentException($"Missing case '{id}' in the Editor.");
                if (item.kind != "batch")
                    throw new ArgumentException($"{id} is a {item.kind} case. Frame and operation cases run in players, where the player loop is the game's own.");
                selected.Add(id);
            }
            var skipped = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string filter in request.filters)
            {
                var matches = catalog.Where(c => CaseFilter.Matches(filter, c.id)).ToList();
                if (matches.Count == 0) throw new ArgumentException($"Filter '{filter}' matched no cases in the Editor.");
                foreach (var c in matches) (c.kind == "batch" ? selected : skipped).Add(c.id);
            }
            if (request.all) foreach (var c in catalog) (c.kind == "batch" ? selected : skipped).Add(c.id);
            if (selected.Count == 0) throw new ArgumentException("No batch cases selected. Frame and operation cases run in players.");
            return (selected.ToArray(), skipped.ToArray());
        }

        // Entry point for unibench run --in-editor, through -executeMethod. The request names the cases to run,
        // which the CLI selects from a catalog this method also returns.
        internal static void RunFromCommandLine()
        {
            string path = Environment.GetEnvironmentVariable(RequestVariable);
            var result = new EditorBenchResult { protocol = SteadyRequest.Version, activeBuildTarget = EditorUserBuildSettings.activeBuildTarget.ToString() };
            int code = 0;
            try
            {
                if (string.IsNullOrEmpty(path)) throw new InvalidOperationException(RequestVariable + " is not set.");
                var request = JsonUtility.FromJson<EditorBenchRequest>(File.ReadAllText(path));
                if (request.protocol != SteadyRequest.Version)
                    throw new InvalidDataException($"The UniBench CLI uses steady-state protocol {request.protocol}, but this Editor's package uses {SteadyRequest.Version}.");
                if (string.IsNullOrEmpty(request.token) || !request.profile.IsValid()) throw new InvalidDataException("Invalid UniBench request.");
                result.token = request.token;
                var suite = Catalog();
                result.cases.AddRange(Cases(suite));
                if (request.command == "run")
                {
                    var (ids, skipped) = Select(result.cases, request);
                    result.skipped = skipped;
                    foreach (string id in ids)
                    {
                        UnityEngine.Debug.Log("UniBench: measuring " + id);
                        result.runs.Add(Run(suite, id, request.profile, request.token));
                    }
                }
                else if (request.command != "list") throw new InvalidDataException("Unknown command: " + request.command);
            }
            catch (Exception error)
            {
                result.error = error.Message;
                UnityEngine.Debug.LogException(error);
                code = 2;
            }
            try
            {
                if (!string.IsNullOrEmpty(path))
                {
                    File.WriteAllText(path + ".tmp", JsonUtility.ToJson(result));
                    File.Copy(path + ".tmp", path + ".result", true);
                    File.Delete(path + ".tmp");
                }
            }
            catch (Exception error)
            {
                UnityEngine.Debug.LogException(error);
                code = 2;
            }
            EditorApplication.Exit(code);
        }
    }
}
