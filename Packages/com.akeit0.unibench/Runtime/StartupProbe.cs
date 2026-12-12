using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEngine;
using UnityEngine.Scripting;

[assembly: AlwaysLinkAssembly]

namespace UniBench
{
    internal static class StartupProbe
    {
        internal static void DescribePlayer(PlayerMetadata data)
        {
            data.backend = Backend;
            data.unity = Application.unityVersion;
            data.buildGuid = Application.buildGUID;
            data.platform = Application.platform.ToString();
            data.cpu = SystemInfo.processorType;
            data.development = Debug.isDebugBuild;
            // The C# compiler marks a debug assembly with DebuggableAttribute(DisableOptimizations). The
            // package's assembly is compiled with the rest of the player's scripts.
            var debuggable = (System.Diagnostics.DebuggableAttribute)Attribute.GetCustomAttribute(
                typeof(StartupProbe).Assembly, typeof(System.Diagnostics.DebuggableAttribute));
            data.scripts = debuggable != null && debuggable.IsJITOptimizerDisabled ? "debug" : "release";
            // Burst moved into the engine in Unity 6.6. The compatibility package can be absent.
#if UNITY_6000_6_OR_NEWER || UNITY_7000_0_OR_NEWER || UNIBENCH_BURST
            data.burst = Unity.Burst.BurstCompiler.IsEnabled ? "enabled" : "disabled";
#else
            data.burst = "absent";
#endif
            var path = Path.Combine(Application.streamingAssetsPath, "com.akeit0.unibench/build-settings.json");
            if (File.Exists(path))
                JsonUtility.FromJsonOverwrite(File.ReadAllText(path), data.buildSettings);
#if !UNITY_EDITOR
            var source = Path.Combine(Application.streamingAssetsPath, "com.akeit0.unibench/provenance.json");
            if (File.Exists(source)) JsonUtility.FromJsonOverwrite(File.ReadAllText(source), data.provenance);
#endif
            data.buildSettings.burstSafetyChecks = "not-applicable";
#if UNITY_EDITOR || !(UNITY_6000_6_OR_NEWER || UNITY_7000_0_OR_NEWER)
            data.buildSettings.managedCodeVariant = "not-applicable";
#endif
#if UNITY_EDITOR
            // The Editor runs its scripts on its own runtime, whatever backend the build target uses, and has no
            // build or player build settings.
            data.backend = Type.GetType("Mono.Runtime") != null ? "mono" : "coreclr";
            data.buildGuid = "editor";
            data.buildSettings.il2cppCompilerConfiguration = "not-applicable";
            data.buildSettings.il2cppCodeGeneration = "not-applicable";
            data.buildSettings.managedStrippingLevel = "not-applicable";
            data.buildSettings.incrementalGc = UnityEngine.Scripting.GarbageCollector.isIncremental ? "enabled" : "disabled";
#endif
#if UNITY_6000_6_OR_NEWER || UNITY_7000_0_OR_NEWER || UNIBENCH_BURST
            if (data.burst == "enabled")
                data.buildSettings.burstSafetyChecks = BurstSafetyProbe.Read() switch
                {
                    0 => "disabled", 1 => "enabled", _ => "unknown"
                };
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AfterSceneLoad()
        {
#if !UNITY_EDITOR
            string token = Environment.GetEnvironmentVariable("UNIBENCH_STARTUP_TOKEN");
            if (string.IsNullOrEmpty(token))
                return;

            try
            {
                int port = int.Parse(Environment.GetEnvironmentVariable("UNIBENCH_STARTUP_PORT"), CultureInfo.InvariantCulture);
                using (var socket = new UdpClient(AddressFamily.InterNetwork))
                {
                    socket.Connect(IPAddress.Loopback, port);
                    // Timestamp receipt of this small marker before collecting metadata.
                    byte[] ready = Encoding.UTF8.GetBytes(token);
                    socket.Send(ready, ready.Length);
                    var marker = new StartupMarker { protocol = StartupMarker.Version, token = token };
                    DescribePlayer(marker);
                    byte[] metadata = Encoding.UTF8.GetBytes(JsonUtility.ToJson(marker));
                    socket.Send(metadata, metadata.Length);
                    socket.Client.ReceiveTimeout = 5000;
                    var peer = new IPEndPoint(IPAddress.Any, 0);
                    if (Encoding.UTF8.GetString(socket.Receive(ref peer)) != token)
                        throw new InvalidOperationException("Unexpected UniBench acknowledgement.");
                }
                Application.Quit(0);
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                Application.Quit(2);
            }
#endif
        }

#if ENABLE_IL2CPP
        private const string Backend = "il2cpp";
#elif ENABLE_CORECLR
        private const string Backend = "coreclr";
#elif ENABLE_MONO
        private const string Backend = "mono";
#else
        private const string Backend = "unknown";
#endif
    }
}
