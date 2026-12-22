using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CadenceStudio.Core.Updates;

/// <summary>
/// Executable path of a process, read with the least access that allows it. Process.MainModule is
/// not used for identity: it is null until the loader has populated the module list, which made a
/// just-launched process look like a null reference instead of the expected executable.
/// </summary>
public static class ProcessImage
{
    public static string PathOf(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        // Process.SafeHandle asks for full access, which an elevated or protected process denies.
        using var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, process.Id);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the process.");
        var buffer = new char[32_768];
        var size = buffer.Length;
        if (!QueryFullProcessImageName(handle, 0, buffer, ref size) || size <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the process image path.");
        return new string(buffer, 0, size);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, [Out] char[] path, ref int size);
}
