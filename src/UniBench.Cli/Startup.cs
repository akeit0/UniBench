using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace UniBench.Cli;

internal static class Startup
{
    public static async Task<Trial> Measure(Run run, int index, string directory, CancellationToken cancel)
    {
        if (run.CooldownMs > 0) await Task.Delay(run.CooldownMs, cancel);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(run.TimeoutSeconds));
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var player = new Process();
        var start = Program.PlayerStart(run.Executable, directory, index, run.Headless);
        // Keep paired comparison stdout available for a single machine-readable result.
        start.RedirectStandardOutput = start.RedirectStandardError = run.Pairing != null;
        string token = Guid.NewGuid().ToString("N");
        byte[] tokenBytes = Encoding.UTF8.GetBytes(token);
        start.Environment["UNIBENCH_STARTUP_TOKEN"] = token;
        start.Environment["UNIBENCH_STARTUP_PORT"] = ((IPEndPoint)socket.Client.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture);
        player.StartInfo = start;
        bool started = false;
        Task<(UdpReceiveResult, long)>? marker = null;
        long? ticks = null;
        PlayerInfo? info = null;
        string? error = null;
        try
        {
            cancel.ThrowIfCancellationRequested();
            // A dedicated thread blocks on the socket and stamps the marker as soon as it arrives, so
            // thread-pool scheduling after an await never adds to the measured interval.
            marker = StampedReceive(socket, deadline.Token);
            long origin = Stopwatch.GetTimestamp();
            started = player.Start();
            if (!started) throw new IOException("Player did not start.");
            if (start.RedirectStandardOutput)
            {
                player.BeginOutputReadLine();
                player.BeginErrorReadLine();
            }
            var exit = player.WaitForExitAsync(deadline.Token);
            async Task<(UdpReceiveResult Packet, long Stamp)> Receive(Task<(UdpReceiveResult, long)> receive)
            {
                await Task.WhenAny(receive, exit);
                deadline.Token.ThrowIfCancellationRequested();
                if (!receive.IsCompleted)
                    throw new IOException($"Player exited before completing the handshake (code {player.ExitCode}). See the player log.");
                return await receive;
            }
            async Task<(UdpReceiveResult, long)> Next() => (await socket.ReceiveAsync(deadline.Token), 0);
            var ready = await Receive(marker!);
            if (!ready.Packet.Buffer.AsSpan().SequenceEqual(tokenBytes))
                throw new InvalidDataException("Unexpected startup marker.");
            ticks = ready.Stamp - origin;
            var metadata = (await Receive(Next())).Packet;
            using var json = JsonDocument.Parse(metadata.Buffer);
            var root = json.RootElement;
            if (!metadata.RemoteEndPoint.Equals(ready.Packet.RemoteEndPoint) ||
                root.GetProperty("protocol").GetInt32() != 1 || root.GetProperty("token").GetString() != token)
                throw new InvalidDataException("Player protocol or launch token mismatch.");
            info = root.Deserialize<PlayerInfo>(Program.Json);
            if (info?.IsValid() != true)
                throw new InvalidDataException("Invalid Unity build metadata or unsupported player platform/backend.");
            await socket.SendAsync(tokenBytes, metadata.RemoteEndPoint, deadline.Token);
            await exit;
            if (player.ExitCode != 0) throw new IOException($"Player exited with code {player.ExitCode}.");
        }
        catch (OperationCanceledException)
        {
            error = cancel.IsCancellationRequested ? "Cancelled." : $"Timed out after {run.TimeoutSeconds} seconds. Check that the Player includes UniBench.";
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            deadline.Cancel();
            if (started && !player.HasExited)
            {
                try { player.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (player.HasExited) { }
                await player.WaitForExitAsync();
            }
        }
        // The cancelled deadline stops a receiver still waiting after a failure. Observe its outcome.
        if (marker != null) await marker.ContinueWith(_ => { }, TaskScheduler.Default);
        return new Trial(index, ticks, info, started ? player.ExitCode : null, error);
    }

    // Closing a socket does not wake a thread blocked in recv on macOS, so the thread waits in short
    // polls until a datagram arrives or the launch ends. Poll returns as soon as one is readable.
    private static Task<(UdpReceiveResult, long)> StampedReceive(UdpClient socket, CancellationToken stop)
    {
        var result = new TaskCompletionSource<(UdpReceiveResult, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                while (!socket.Client.Poll(50_000, SelectMode.SelectRead))
                {
                    if (stop.IsCancellationRequested)
                    {
                        result.SetCanceled(stop);
                        return;
                    }
                }
                var remote = new IPEndPoint(IPAddress.Any, 0);
                byte[] buffer = socket.Receive(ref remote);
                long stamp = Stopwatch.GetTimestamp();
                result.SetResult((new UdpReceiveResult(buffer, remote), stamp));
            }
            catch (Exception e) { result.SetException(e); }
        }) { IsBackground = true, Name = "UniBench startup marker", Priority = ThreadPriority.AboveNormal };
        thread.Start();
        return result.Task;
    }
}
