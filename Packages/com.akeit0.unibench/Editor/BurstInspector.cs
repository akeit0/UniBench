using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace UniBench.Editor
{
    // -executeMethod entry point. Keep the reflection boundary in the Editor package so projects
    // without built-in Burst can still compile UniBench and use the rest of the tool.
    internal static class BurstInspector
    {
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal static void Export()
        {
            var args = Environment.GetCommandLineArgs();
            string Option(string key)
            {
                int i = Array.IndexOf(args, key);
                return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
            }
            string output = Option("-unibenchOutput") ?? throw new ArgumentException("Missing output path.");
            try
            {
                File.WriteAllText(output, Inspect(Option("-unibenchMethod"), Option("-unibenchDump"), Option("-unibenchCpu")));
            }
            catch (Exception e)
            {
                File.WriteAllText(output + ".error", e.GetBaseException().Message);
                throw;
            }
        }

        private static string Inspect(string method, string dump, string cpu)
        {
            var compiler = Type.GetType("Unity.Burst.BurstCompiler, UnityEngine.BurstModule");
            var gui = Type.GetType("Unity.Burst.Editor.BurstInspectorGUI, UnityEditor.BurstModule");
            var entries = compiler?.GetMethod("GetInspectorEntryPoints", Static);
            var disassemble = gui?.GetMethod("GetDisassembly", Static);
            var isError = gui?.GetMethod("IsBurstError", Static);
            var cpus = gui?.GetField("TargetCpuNames", Static)?.GetValue(null) as string[];
            if (entries == null || disassemble == null || isError == null || cpus == null)
                throw new NotSupportedException("Burst codegen requires the built-in Burst Inspector API verified with Unity 6000.6.");

            var targets = ((Array)entries.Invoke(null, null)).Cast<object>().Select(t =>
            {
                string Field(string name) => (string)(t.GetType().GetField(name, Instance)
                    ?? throw new MissingFieldException(t.GetType().FullName, name)).GetValue(t);
                return new { Name = Field("FullName"), Id = Field("MethodName"), Options = Field("DefaultOptions") };
            }).OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToArray();
            if (method == null)
            {
                // A signature can occur in more than one assembly. Print a selectable ID in that case.
                var names = targets.GroupBy(t => t.Name).SelectMany(g => g.Count() == 1 ? new[] { g.Key } : g.Select(t => t.Id));
                return string.Concat(names.Select(n => n + "\n"));
            }
            var matches = targets.Where(t => t.Name == method || t.Id == method || t.Name.Split('(')[0] == method).ToArray();
            if (matches.Length == 0)
                throw new ArgumentException($"No Burst Inspector target matches '{method}'. Omit METHOD to list the project's targets.");
            if (matches.Length > 1)
                throw new ArgumentException($"Ambiguous Burst target '{method}'. Omit METHOD and select a listed signature or ID.");
            if (!cpus.Contains(cpu))
                throw new ArgumentException($"Unknown Burst CPU '{cpu}'. Available: {string.Join(", ", cpus)}");
            var target = matches[0];
            string options = target.Options + "\n--target=" + cpu + "\n--debug=0\n--dump=" + dump;
            string text = (string)disassemble.Invoke(null, new object[] { target.Id, options });
            if (text == null || (string.IsNullOrWhiteSpace(text) && dump != "IRPassAnalysis"))
                throw new InvalidDataException($"Burst returned no {dump} output for {target.Name}.");
            if (text.StartsWith("Failed to compile:", StringComparison.Ordinal) || (bool)isError.Invoke(null, new object[] { text }))
                throw new InvalidOperationException(text);
            return text;
        }
    }
}
