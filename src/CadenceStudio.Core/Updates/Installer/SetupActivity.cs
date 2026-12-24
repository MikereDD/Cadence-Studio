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
    private const int SystemProcessInformation = 5;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const int MaximumSnapshotBytes = 64 * 1024 * 1024;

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

        var bootRestarted = WindowsBootSession.Restarted(t.SetupBootIdentity, WindowsBootSession.Identity());
        return Evaluate(t, processes, entry => StartTicks(entry.Id, entry.CreateUtcTicks), bootRestarted);
    }

    internal enum Lookup { Found, Gone, Unknown }

    internal sealed record ProcessEntry(int Id, int ParentId, string Name, long? CreateUtcTicks);

    internal static SetupObservation Evaluate(
        InstallerUpdateTransaction t,
        IReadOnlyList<ProcessEntry> processes,
        Func<ProcessEntry, (Lookup State, long Ticks)> resolveStart,
        bool bootRestarted)
    {
        var stub = Path.GetFileName(t.InstallerPath);
        var worker = Path.ChangeExtension(stub, ".tmp");
        foreach (var p in processes)
            if (p.Name.Equals(stub, StringComparison.OrdinalIgnoreCase) || p.Name.Equals(worker, StringComparison.OrdinalIgnoreCase))
                return new(SetupActivity.Active, $"{p.Name} is running as PID {p.Id}");

        if (t.SetupProcessId is not int pid || t.SetupProcessStartUtcTicks is not long startTicks)
            return new(SetupActivity.Quiet, "no Setup process or mutex exists");
        // Recorded PIDs mean nothing after a restart; the name and mutex evidence above still applies.
        if (bootRestarted)
            return new(SetupActivity.Quiet, "Windows restarted since Setup was started");

        long? pidReusedAt = null;
        var recorded = processes.FirstOrDefault(p => p.Id == pid);
        if (recorded is not null)
        {
            var (state, started) = resolveStart(recorded);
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
                var (state, started) = resolveStart(child);
                if (state == Lookup.Gone) continue;
                if (state == Lookup.Unknown) return new(SetupActivity.Unknown, $"possible Setup child {child.Name} (PID {child.Id}) could not be examined");
                // Started before our process, or after its PID was reused: some other parent's child.
                if (started < parent.From || (parent.Until is long until && started >= until)) continue;
                return new(SetupActivity.Active, $"Setup descendant {child.Name} is running as PID {child.Id}");
            }
        }
        return new(SetupActivity.Quiet, "the recorded Setup and its descendants have exited");
    }

    internal static (Lookup State, long Ticks) StartTicks(int pid, long? snapshotCreateTicks)
    {
        var handle = OpenProcess(QueryLimited, false, pid);
        if (handle == IntPtr.Zero)
        {
            if (Marshal.GetLastWin32Error() == InvalidParameter) return (Lookup.Gone, 0);
            // Protected processes (e.g. csrss.exe, winlogon.exe) refuse OpenProcess with ACCESS_DENIED.
            // Use the kernel CreateTime captured in the same SystemProcessInformation snapshot so a
            // process that started before Setup is not mistaken for a Setup descendant (N-02), while
            // any protected process started at or after Setup still reports Found and fails closed as Active.
            if (snapshotCreateTicks is long kernelTicks) return (Lookup.Found, kernelTicks);
            return (Lookup.Unknown, 0);
        }
        try
        {
            // A terminated process stays openable while anyone holds a handle to it.
            if (GetExitCodeProcess(handle, out var code) && code != 259) return (Lookup.Gone, 0);
            if (GetProcessTimes(handle, out var created, out _, out _, out _))
                return (Lookup.Found, DateTime.FromFileTimeUtc(created).Ticks);
            if (snapshotCreateTicks is long kernelTicks) return (Lookup.Found, kernelTicks);
            return (Lookup.Unknown, 0);
        }
        finally { CloseHandle(handle); }
    }

    internal static List<ProcessEntry> Snapshot()
    {
        // SystemProcessInformation (64-bit LLP64 layout) returns PID, parent PID, image name, and
        // kernel CreateTime atomically for all processes including Protected Process Light (PPL)
        // system processes without calling OpenProcess.
        if (IntPtr.Size == 8)
            return SnapshotSystemProcessInformation64();
        return SnapshotToolhelp();
    }

    private static List<ProcessEntry> SnapshotSystemProcessInformation64()
    {
        var size = 512 * 1024;
        var buffer = IntPtr.Zero;
        try
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                buffer = Marshal.AllocHGlobal(size);
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == 0) break;
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                if (status == StatusInfoLengthMismatch)
                {
                    var nextSize = Math.Max(needed + 65536, size * 2);
                    if (nextSize <= size || nextSize > MaximumSnapshotBytes)
                        throw new Win32Exception("System process table exceeded bounded snapshot size.");
                    size = nextSize;
                    continue;
                }
                throw new Win32Exception($"NtQuerySystemInformation failed with NTSTATUS 0x{status:X8}.");
            }

            if (buffer == IntPtr.Zero)
                throw new Win32Exception("System process table snapshot did not stabilize.");

            var list = new List<ProcessEntry>();
            var offset = 0;
            while (true)
            {
                if (offset < 0 || offset + 0x60 > size)
                    throw new Win32Exception("System process entry exceeded snapshot buffer.");
                var entry = IntPtr.Add(buffer, offset);
                var nextOffset = Marshal.ReadInt32(entry, 0x00);
                var createFileTime = Marshal.ReadInt64(entry, 0x20);
                var nameBytes = (ushort)Marshal.ReadInt16(entry, 0x38);
                var namePtr = Marshal.ReadIntPtr(entry, 0x40);
                var pid = unchecked((int)Marshal.ReadIntPtr(entry, 0x50).ToInt64());
                var parentId = unchecked((int)Marshal.ReadIntPtr(entry, 0x58).ToInt64());

                var name = nameBytes > 0 && namePtr != IntPtr.Zero
                    ? Marshal.PtrToStringUni(namePtr, nameBytes / 2) ?? string.Empty
                    : string.Empty;

                long? createTicks = null;
                if (createFileTime > 0)
                {
                    try { createTicks = DateTime.FromFileTimeUtc(createFileTime).Ticks; }
                    catch (ArgumentOutOfRangeException) { createTicks = null; }
                }

                list.Add(new ProcessEntry(pid, parentId, name, createTicks));
                if (nextOffset == 0) break;
                if (nextOffset < 0 || offset > size - nextOffset)
                    throw new Win32Exception("System process entry link offset was invalid.");
                offset += nextOffset;
            }
            return list;
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    private static List<ProcessEntry> SnapshotToolhelp()
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var list = new List<ProcessEntry>();
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
            do list.Add(new((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile, null));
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

    [DllImport("ntdll.dll")]
    private static extern uint NtQuerySystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength, out int returnLength);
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
