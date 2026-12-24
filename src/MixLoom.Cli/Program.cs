using System.Text;
using MixLoom.Engine.AudioDevices;
using MixLoom.Engine.Contracts;

Console.OutputEncoding = Encoding.UTF8;
var arguments = Environment.GetCommandLineArgs().Skip(1).ToArray();

if (arguments.Length == 0 || arguments[0] is "-h" or "--help" or "help")
{
    PrintUsage();
    return 0;
}

switch (arguments[0].ToLowerInvariant())
{
    case "list-devices":
    case "devices":
    {
        var flows = arguments.Length > 1 && arguments[1].Equals("capture", StringComparison.OrdinalIgnoreCase)
            ? new[] { AudioFlow.Capture }
            : arguments.Length > 1 && arguments[1].Equals("render", StringComparison.OrdinalIgnoreCase)
                ? new[] { AudioFlow.Render }
                : new[] { AudioFlow.Render, AudioFlow.Capture };

        foreach (var flow in flows)
        {
            Console.WriteLine(flow == AudioFlow.Render ? "播放端点：" : "录音端点：");
            foreach (var device in DeviceCatalog.List(flow))
            {
                Console.WriteLine($"  {(device.IsDefault ? "*" : " ")} {device.Name}");
                Console.WriteLine($"      {device.Id}");
            }
        }

        return 0;
    }

    case "version":
    case "--version":
        Console.WriteLine(typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0");
        return 0;

    case "tone":
        return MixLoom.Cli.Checks.RunTone(arguments.Length > 1 && int.TryParse(arguments[1], out var toneSeconds)
            ? Math.Clamp(toneSeconds, 1, 60)
            : 5);

    case "audio-check":
        return MixLoom.Cli.Checks.RunAudioCheck(arguments.Length > 1 && int.TryParse(arguments[1], out var audioSeconds)
            ? Math.Clamp(audioSeconds, 2, 30)
            : 4);

    case "takeover-check":
        return MixLoom.Cli.Checks.RunTakeoverCheck(arguments.Length > 1 && int.TryParse(arguments[1], out var takeoverSeconds)
            ? Math.Clamp(takeoverSeconds, 3, 30)
            : 5);

    default:
        Console.Error.WriteLine($"未知命令：{arguments[0]}");
        PrintUsage();
        return 1;
}

static void PrintUsage()
{
    Console.WriteLine("MixLoom.Cli");
    Console.WriteLine("  list-devices [render|capture]   列出音频端点");
    Console.WriteLine("  audio-check [秒]                真实设备环回自检（不改应用路由）");
    Console.WriteLine("  takeover-check [秒]             应用接管改道与恢复自检（仅针对自检进程）");
    Console.WriteLine("  tone [秒]                       播放 1kHz 测试音到默认播放设备");
    Console.WriteLine("  version                         显示版本");
}
