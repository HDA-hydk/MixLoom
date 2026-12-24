using System.Diagnostics;
using System.Runtime.InteropServices;
using MixLoom.Engine.AudioDevices;

namespace MixLoom.Engine.AppRouting;

/// <summary>按父子关系展开进程树。接管时快照一次，之后新建的子进程不再纳入。</summary>
internal static class ProcessTree
{
    public static IReadOnlyList<ProcessInfo> GetFamily(int rootProcessId)
    {
        var processes = ReadProcesses();
        var children = processes
            .Where(p => p.ParentProcessId > 0)
            .GroupBy(p => p.ParentProcessId)
            .ToDictionary(g => g.Key, g => g.Select(p => p.ProcessId).ToList());

        var result = new Dictionary<int, ProcessInfo>();
        var pending = new Stack<int>();
        pending.Push(rootProcessId);
        while (pending.Count > 0)
        {
            var pid = pending.Pop();
            if (!result.TryGetValue(pid, out var info))
            {
                info = processes.FirstOrDefault(p => p.ProcessId == pid) ?? CreateFallback(pid);
                result[pid] = info;
            }

            if (children.TryGetValue(pid, out var childIds))
            {
                foreach (var childId in childIds)
                {
                    if (!result.ContainsKey(childId))
                    {
                        pending.Push(childId);
                    }
                }
            }
        }

        return result.Values.ToList();
    }

    /// <summary>
    /// 从这批 PID 里挑出最顶层的那些：父进程不在这批里的算顶层。
    /// 浏览器、短视频这类程序都是一个主进程带一堆同路径的子进程，采集只认「根进程整棵树」，
    /// 所以要先找到主进程，不能随手挑一个子进程。
    /// </summary>
    public static IReadOnlyList<int> TopmostRoots(IReadOnlyCollection<int> candidates)
    {
        if (candidates.Count == 0)
        {
            return Array.Empty<int>();
        }

        var parents = new Dictionary<int, int>();
        foreach (var process in ReadProcesses())
        {
            parents[process.ProcessId] = process.ParentProcessId;
        }

        var set = new HashSet<int>(candidates);
        var roots = new List<int>();
        foreach (var pid in candidates)
        {
            var current = pid;
            var isTop = true;

            // 有的系统/驱动进程会把父进程报成自己（甚至形成环），
            // 光靠 parent > 0 会在原地打转把命令线程卡死，所以再加「父进程不能是自己」和层数上限。
            for (var depth = 0; depth < 64; depth++)
            {
                if (!parents.TryGetValue(current, out var parent) || parent <= 0 || parent == current)
                {
                    break;
                }

                if (set.Contains(parent))
                {
                    isTop = false;
                    break;
                }

                current = parent;
            }

            if (isTop)
            {
                roots.Add(pid);
            }
        }

        roots.Sort();
        return roots;
    }

    private static List<ProcessInfo> ReadProcesses()
    {
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == InvalidHandleValue)
        {
            return new List<ProcessInfo>();
        }

        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            var result = new List<ProcessInfo>();
            if (!Process32First(snapshot, ref entry))
            {
                return result;
            }

            do
            {
                result.Add(new ProcessInfo(
                    entry.th32ProcessID,
                    entry.th32ParentProcessID,
                    entry.szExeFile,
                    TryGetPath(entry.th32ProcessID)));
                entry.dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>();
            }
            while (Process32Next(snapshot, ref entry));

            return result;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    private static ProcessInfo CreateFallback(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return new ProcessInfo(pid, 0, process.ProcessName, null);
        }
        catch
        {
            return new ProcessInfo(pid, 0, $"PID {pid}", null);
        }
    }

    private static string? TryGetPath(int pid)
    {
        // 受保护进程（带反作弊的游戏等）读不了 MainModule，走内核查镜像路径。
        return AppSessionCatalog.TryGetProcessPath(pid);
    }

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public int th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public int th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

internal sealed record ProcessInfo(int ProcessId, int ParentProcessId, string Name, string? Path);
