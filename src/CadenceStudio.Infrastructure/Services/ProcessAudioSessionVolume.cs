using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace CadenceStudio.Infrastructure.Services;

/// <summary>
/// Reads the Windows per-application session volume of a process tree (WebView2 renders audio
/// in a child of the browser process). Read-only: volumes and mute states are never changed.
/// </summary>
internal static class ProcessAudioSessionVolume
{
    public static float? Read(int rootProcessId)
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var manager = device.AudioSessionManager;
        manager.RefreshSessions();
        var sessions = manager.Sessions;
        float? loudest = null;
        for (var index = 0; index < sessions.Count; index++)
        {
            using var session = sessions[index];
            var processId = (int)session.GetProcessID;
            if (processId <= 0 || !IsInTree(processId, rootProcessId))
            {
                continue;
            }

            var volume = session.SimpleAudioVolume.Mute ? 0f : session.SimpleAudioVolume.Volume;
            loudest = loudest is { } current ? Math.Max(current, volume) : volume;
        }

        return loudest;
    }

    private static bool IsInTree(int processId, int rootProcessId)
    {
        for (var depth = 0; depth < 8 && processId > 4; depth++)
        {
            if (processId == rootProcessId)
            {
                return true;
            }

            processId = ParentProcessId(processId);
        }

        return false;
    }

    private static int ParentProcessId(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            var info = new ProcessBasicInformation();
            return NtQueryInformationProcess(process.Handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
                ? (int)info.InheritedFromUniqueProcessId
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus;
        public IntPtr PebBaseAddress;
        public IntPtr AffinityMask;
        public IntPtr BasePriority;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass,
        ref ProcessBasicInformation information, int length, out int returnLength);
}
