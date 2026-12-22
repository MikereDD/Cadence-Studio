using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CadenceStudio.Core.Updates.Installer;

public enum SetupActivity
{
    /// <summary>Affirmatively established: no Setup process, descendant or Setup mutex exists.</summary>
    Quiet,
    Active,
    /// <summary>The state could not be established. Callers treat this exactly like <see cref="Active"/>.</summary>
    Unknown
}

public sealed record SetupObservation(SetupActivity Activity, string Detail);

/// <summary>
/// Decides whether any part of Setup can still be writing. Inno runs as a stub (the downloaded .exe) and
/// a worker extracted to %TEMP%\is-*.tmp\&lt;name&gt;.tmp that does all the work while holding SetupMutex,
/// so the recorded stub PID alone proves nothing. Quiet requires all of: neither Setup mutex exists; no
/// process carries the stub or worker name of this release; the recorded stub is gone; and, within the
/// same Windows session of recorded PIDs, no process descends from it.
/// </summary>
[SupportedOSPlatform("windows")]
public static class SetupActivityProbe
{
    private const uint Synchronize = 0x00100000;
    private const uint QueryLimited = 0x1000;
    private const int FileNotFound = 2;
    private const int InvalidParameter = 87;
    private const int NoMoreFiles = 18;

    public static SetupObservation Observe(InstallerUpdateTransaction t)
    {
        foreach (var name in InstallerUpdateProtocol.SetupMutexNames)
        {
            var handle = OpenMutexW(Synchronize, false, name);
            var error = Marshal.GetLastWin32Error();
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
                return new(SetupActivity.Active, "the Setup mutex " + name + " is held");
            }
            if (error != FileNotFound) return new(SetupActivity.Unknown, $"the Setup mutex {name} could not be examined (error {error})");
        }

        List<ProcessEntry> processes;
        try { processes = Snapshot(); }
        catch (Win32Exception exception) { return new(SetupActivity.Unknown, "processes could not be enumerated: " + exception.Message); }

        var stub = Path.GetFileName(t.InstallerPath);
        var worker = Path.ChangeExtension(stub, ".tmp");
        foreach (var p in processes)
            if (p.Name.Equals(stub, StringComparison.OrdinalIgnoreCase) || p.Name.Equals(worker, StringComparison.OrdinalIgnoreCase))
                return new(SetupActivity.Active, $"{p.Name} is running as PID {p.Id}");

        if (t.SetupProcessId is not int pid || t.SetupProcessStartUtcTicks is not long startTicks)
            return new(SetupActivity.Quiet, "no Setup process or mutex exists");
        // Recorded PIDs mean nothing after a restart; the name and mutex evidence above still applies.
        if (WindowsBootSession.Restarted(t.SetupBootIdentity, WindowsBootSession.Identity()))
            return new(SetupActivity.Quiet, "Windows restarted since Setup was started");

        long? pidReusedAt = null;
        if (processes.Any(p => p.Id == pid))
        {
            var (state, started) = StartTicks(pid);
            if (state == Lookup.Unknown) return new(SetupActivity.Unknown, $"PID {pid} exists but its identity could not be read");
            if (state == Lookup.Found && started == startTicks) return new(SetupActivity.Active, $"the recorded Setup process {pid} is running");
            if (state == Lookup.Found) pidReusedAt = started;
        }

        var ours = new Queue<(int Id, long From, long? Until)>();
        ours.Enqueue((pid, startTicks, pidReusedAt));
        var seen = new HashSet<int> { pid };
        while (ours.TryDequeue(out var parent))
        {
            foreach (var child in processes.Where(p => p.ParentId == parent.Id && !seen.Contains(p.Id)))
            {
                var (state, started) = StartTicks(child.Id);
                if (state == Lookup.Gone) continue;
                if (state == Lookup.Unknown) return new(SetupActivity.Unknown, $"possible Setup child {child.Name} (PID {child.Id}) could not be examined");
                // Started before our process, or after its PID was reused: some other parent's child.
                if (started < parent.From || (parent.Until is long until && started >= until)) continue;
                return new(SetupActivity.Active, $"Setup descendant {child.Name} is running as PID {child.Id}");
            }
        }
        return new(SetupActivity.Quiet, "the recorded Setup and its descendants have exited");
    }

    private enum Lookup { Found, Gone, Unknown }

    private static (Lookup State, long Ticks) StartTicks(int pid)
    {
        var handle = OpenProcess(QueryLimited, false, pid);
        if (handle == IntPtr.Zero)
            return (Marshal.GetLastWin32Error() == InvalidParameter ? Lookup.Gone : Lookup.Unknown, 0);
        try
        {
            if (!GetProcessTimes(handle, out var created, out _, out _, out _)) return (Lookup.Unknown, 0);
            // A terminated process stays openable while anyone holds a handle to it.
            if (GetExitCodeProcess(handle, out var code) && code != 259) return (Lookup.Gone, 0);
            return (Lookup.Found, DateTime.FromFileTimeUtc(created).Ticks);
        }
        finally { CloseHandle(handle); }
    }

    private sealed record ProcessEntry(int Id, int ParentId, string Name);

    private static List<ProcessEntry> Snapshot()
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var list = new List<ProcessEntry>();
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
            do list.Add(new((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile));
            while (Process32NextW(snapshot, ref entry));
            var error = Marshal.GetLastWin32Error();
            if (error != NoMoreFiles) throw new Win32Exception(error);
            return list;
        }
        finally { CloseHandle(snapshot); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenMutexW(uint access, bool inherit, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
}
