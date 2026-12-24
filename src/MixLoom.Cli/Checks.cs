using System.Diagnostics;
using System.Globalization;
using MixLoom.Engine;
using MixLoom.Engine.AppRouting;
using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.Contracts;
using MixLoom.Engine.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MixLoom.Cli;

/// <summary>
/// 真实设备自检。所有测试都使用临时配置目录，绝不碰用户的 graph.json，
/// 结束时删除临时文件；应用改道测试只针对自检自己拉起的临时进程。
/// </summary>
internal static class Checks
{
    public static int RunAudioCheck(int seconds)
    {
        var devices = DeviceCatalog.List(AudioFlow.Render);
        var toneDevice = devices.FirstOrDefault(item => item.IsDefault) ?? devices.FirstOrDefault();
        var outputDevice = devices.FirstOrDefault(item => item.Id != toneDevice?.Id);

        if (toneDevice is null || outputDevice is null)
        {
            Console.Error.WriteLine("需要至少两个播放端点：一个放测试音，一个作为输出。");
            return 2;
        }

        Console.WriteLine("== 音频链路自检 ==");
        Console.WriteLine($"测试音设备：{toneDevice.Name}");
        Console.WriteLine($"输出设备：  {outputDevice.Name}");

        return RunWithEngine("audio-check", async engine =>
        {
            await engine.AddOutputAsync(outputDevice.Id);
            var snapshot = await engine.AddInputAsync(InputKind.DeviceLoopback, toneDevice.Id, null);
            var input = snapshot.Inputs.LastOrDefault(item =>
                item.Kind == InputKind.DeviceLoopback && item.DeviceId == toneDevice.Id);
            var output = snapshot.Outputs.LastOrDefault(item => item.DeviceId == outputDevice.Id);
            if (input is null || output is null)
            {
                Console.Error.WriteLine("添加端点失败。");
                return 3;
            }

            await engine.ConnectAsync(input.Id, output.Id);

            using var tone = TonePlayer.Start(seconds + 2, 1000, 0.08);
            await Task.Delay(TimeSpan.FromSeconds(1.5));

            var clock = Stopwatch.StartNew();
            var first = await SampleAsync(engine, input.Id, output.Id, clock.Elapsed.TotalSeconds);
            await Task.Delay(TimeSpan.FromSeconds(3));
            var second = await SampleAsync(engine, input.Id, output.Id, clock.Elapsed.TotalSeconds);

            Console.WriteLine($"1.5s：输入 {first.InputLevel}，连接 {first.ConnectionLevel}，输出 {first.OutputLevel}，"
                              + $"缓冲 {first.BufferedMilliseconds} ms，欠载 {first.UnderrunFrames}，采集帧 {first.CapturedFrames}");
            var expectedFrames = (long)((second.ElapsedSeconds - first.ElapsedSeconds) * 48000);
            Console.WriteLine($"4.5s：输入 {second.InputLevel}，连接 {second.ConnectionLevel}，输出 {second.OutputLevel}，"
                              + $"缓冲 {second.BufferedMilliseconds} ms，欠载 {second.UnderrunFrames}，采集帧 {second.CapturedFrames}"
                              + $"（{second.ElapsedSeconds - first.ElapsedSeconds:F3}s 内 +{second.CapturedFrames - first.CapturedFrames} 帧，"
                              + $"期望 {expectedFrames}，偏差 {(second.CapturedFrames - first.CapturedFrames - expectedFrames) * 100.0 / expectedFrames:F2}%）");

            var ok = second.InputState == InputState.Running
                     && second.CapturedFrames > 0
                     && second.InputMeter > 0.001f
                     && second.ConnectionState == ConnectionState.Active
                     && second.ConnectionMeter > 0.001f
                     && second.OutputState == OutputState.Running
                     && second.OutputMeter > 0.001f;
            Console.WriteLine(ok ? "结果：通过" : "结果：失败");
            return ok ? 0 : 4;
        });
    }

    private sealed record SampleResult(
        InputState InputState,
        OutputState OutputState,
        ConnectionState ConnectionState,
        long CapturedFrames,
        float InputMeter,
        float ConnectionMeter,
        float OutputMeter,
        int BufferedMilliseconds,
        long UnderrunFrames,
        long DroppedFrames,
        double ElapsedSeconds)
    {
        public string InputLevel => Format(InputMeter);
        public string ConnectionLevel => Format(ConnectionMeter);
        public string OutputLevel => Format(OutputMeter);
    }

    private static async Task<SampleResult> SampleAsync(
        IAudioEngine engine,
        string inputId,
        string outputId,
        double elapsedSeconds)
    {
        var meters = engine.CaptureMeters();
        var state = await engine.RefreshSnapshotAsync();
        var input = state.Inputs.First(item => item.Id == inputId);
        var output = state.Outputs.First(item => item.Id == outputId);
        var connection = state.Connections.First(item => item.InputId == inputId && item.OutputId == outputId);
        return new SampleResult(
            input.State,
            output.State,
            connection.State,
            input.CapturedFrames,
            meters.Inputs.FirstOrDefault(item => item.Id == inputId)?.Level ?? 0f,
            meters.Connections.FirstOrDefault(item => item.InputId == inputId && item.OutputId == outputId)?.Level ?? 0f,
            meters.Outputs.FirstOrDefault(item => item.Id == outputId)?.Level ?? 0f,
            connection.BufferedMilliseconds,
            output.UnderrunFrames,
            output.DroppedFrames,
            elapsedSeconds);
    }

    public static int RunTakeoverCheck(int seconds)
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            Console.Error.WriteLine("找不到自检可执行文件路径。");
            return 2;
        }

        var devices = DeviceCatalog.List(AudioFlow.Render);
        var toneDevice = devices.FirstOrDefault(item => item.IsDefault) ?? devices.FirstOrDefault();
        var relayDevice = devices.FirstOrDefault(item =>
                              item.Id != toneDevice?.Id &&
                              item.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase))
                          ?? devices.FirstOrDefault(item => item.Id != toneDevice?.Id);
        var outputDevice = devices.FirstOrDefault(item =>
                               item.Id != toneDevice?.Id && item.Id != relayDevice?.Id);

        if (toneDevice is null || relayDevice is null || outputDevice is null)
        {
            Console.Error.WriteLine("需要三个播放端点：测试音、中转设备、输出设备。");
            return 2;
        }

        Console.WriteLine("== 应用接管自检 ==");
        Console.WriteLine($"测试应用：  {executable}");
        Console.WriteLine($"测试音设备：{toneDevice.Name}");
        Console.WriteLine($"中转设备：  {relayDevice.Name}");
        Console.WriteLine($"输出设备：  {outputDevice.Name}");

        using var tone = Process.Start(new ProcessStartInfo(executable, $"tone {seconds + 8}")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (tone is null)
        {
            Console.Error.WriteLine("无法启动测试应用进程。");
            return 2;
        }

        try
        {
            return RunWithEngine("takeover-check", async engine =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1.5));
                var childPid = tone.Id;
                string? originalMultimedia;
                string? originalConsole;
                string? originalCommunications;
                using (var policy = new AudioPolicyConfig())
                {
                    originalConsole = policy.GetOutputEndpoint(childPid, AudioRole.Console);
                    originalMultimedia = policy.GetOutputEndpoint(childPid, AudioRole.Multimedia);
                    originalCommunications = policy.GetOutputEndpoint(childPid, AudioRole.Communications);
                }

                await engine.UpdateSettingsAsync(new SettingsPatch(RelayDeviceId: relayDevice.Id));
                await engine.AddOutputAsync(outputDevice.Id);
                var snapshot = await engine.AddInputAsync(InputKind.AppTakeover, null, executable);
                var input = snapshot.Inputs.LastOrDefault(item => item.Kind == InputKind.AppTakeover);
                var output = snapshot.Outputs.LastOrDefault(item => item.DeviceId == outputDevice.Id);
                if (input is null || output is null)
                {
                    Console.Error.WriteLine("添加应用输入失败。");
                    return 3;
                }

                await engine.ConnectAsync(input.Id, output.Id);
                await Task.Delay(TimeSpan.FromSeconds(2));

                var running = await engine.RefreshSnapshotAsync();
                var inputState = running.Inputs.First(item => item.Id == input.Id);
                var connection = running.Connections.First(item => item.InputId == input.Id && item.OutputId == output.Id);
                var meters = engine.CaptureMeters();
                var inputMeter = meters.Inputs.FirstOrDefault(item => item.Id == input.Id)?.Level ?? 0f;

                string? routedMultimedia;
                using (var policy = new AudioPolicyConfig())
                {
                    routedMultimedia = policy.GetOutputEndpoint(childPid, AudioRole.Multimedia);
                }

                Console.WriteLine($"输入状态：{inputState.State}，电平 {Format(inputMeter)}，采集帧 {inputState.CapturedFrames}");
                Console.WriteLine($"连接状态：{connection.State}，缓冲 {connection.BufferedMilliseconds} ms");
                Console.WriteLine($"改道结果：{routedMultimedia ?? "(默认)"}（期望 {relayDevice.Id}）");

                var takeoverOk = inputState.State == InputState.Running
                                 && inputState.CapturedFrames > 0
                                 && inputMeter > 0.001f
                                 && connection.State == ConnectionState.Active
                                 && string.Equals(routedMultimedia, relayDevice.Id, StringComparison.OrdinalIgnoreCase);

                var stopped = await engine.StopAllAsync();
                string? restoredConsole;
                string? restoredMultimedia;
                string? restoredCommunications;
                using (var policy = new AudioPolicyConfig())
                {
                    restoredConsole = policy.GetOutputEndpoint(childPid, AudioRole.Console);
                    restoredMultimedia = policy.GetOutputEndpoint(childPid, AudioRole.Multimedia);
                    restoredCommunications = policy.GetOutputEndpoint(childPid, AudioRole.Communications);
                }

                var stoppedInput = stopped.Inputs.First(item => item.Id == input.Id);
                Console.WriteLine($"stopAll：连接 {stopped.Connections.Count} 条，输入状态 {stoppedInput.State}");
                Console.WriteLine($"恢复结果：{restoredMultimedia ?? "(默认)"}（期望 {originalMultimedia ?? "(默认)"}）");

                var restoreOk = stopped.Connections.Count == 0
                                && string.Equals(restoredConsole, originalConsole, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(restoredMultimedia, originalMultimedia, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(restoredCommunications, originalCommunications, StringComparison.OrdinalIgnoreCase);

                var ok = takeoverOk && restoreOk;
                Console.WriteLine(ok ? "结果：通过" : "结果：失败");
                return ok ? 0 : 4;
            });
        }
        finally
        {
            try
            {
                if (!tone.HasExited)
                {
                    tone.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // 子进程可能已经自己结束。
            }

            tone.Dispose();
        }
    }

    public static int RunTone(int seconds)
    {
        using var tone = TonePlayer.Start(seconds, 1000, 0.08);
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        return 0;
    }

    private static int RunWithEngine(string name, Func<IAudioEngine, Task<int>> body)
    {
        var root = Path.Combine(Path.GetTempPath(), "MixLoom.Check", name);
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(root, "graph.json");
        var logPath = Path.Combine(root, "check.log");
        try
        {
            using var log = new EngineLog(logPath);
            var engine = new EngineHost(log, configPath);
            try
            {
                return body(engine).GetAwaiter().GetResult();
            }
            finally
            {
                engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"自检异常：{ex.Message}");
            return 5;
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("MIXLOOM_KEEP_CHECK_LOG") == "1")
            {
                Console.WriteLine($"日志保留在：{logPath}");
            }
            else
            {
                try
                {
                    Directory.Delete(root, recursive: true);
                }
                catch
                {
                    // 日志句柄未释放时留到下次覆盖即可。
                }
            }
        }
    }

    private static string Format(float value) => value.ToString("F4", CultureInfo.InvariantCulture);

    private sealed class TonePlayer : IDisposable
    {
        private readonly MMDevice _device;
        private readonly WasapiOut _output;

        private TonePlayer(MMDevice device, WasapiOut output)
        {
            _device = device;
            _output = output;
        }

        public static TonePlayer Start(int seconds, double frequency, double gain)
        {
            var enumerator = new MMDeviceEnumerator();
            MMDevice? device = null;
            try
            {
                device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var generator = new SignalGenerator(48000, 2)
                {
                    Gain = gain,
                    Frequency = frequency,
                    Type = SignalGeneratorType.Sin
                };
                var signal = generator.Take(TimeSpan.FromSeconds(seconds));
                var output = new WasapiOut(device, AudioClientShareMode.Shared, false, 100);
                output.Init(signal.ToWaveProvider());
                output.Play();
                return new TonePlayer(device, output);
            }
            catch
            {
                device?.Dispose();
                throw;
            }
            finally
            {
                enumerator.Dispose();
            }
        }

        public void Dispose()
        {
            try
            {
                _output.Stop();
            }
            catch
            {
                // 播放已经结束时停止会抛。
            }

            _output.Dispose();
            _device.Dispose();
        }
    }
}
