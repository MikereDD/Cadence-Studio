using System.Runtime.InteropServices;
using NAudio.Wave;

namespace CadenceStudio.Infrastructure.Services;

/// <summary>
/// Captures the audio rendered by one process and its child processes through the documented
/// WASAPI process-loopback activation (Windows 10 build 20348+). Samples are delivered in
/// memory to the subscriber and are never written anywhere. Content protection is respected:
/// if Windows delivers silence, silence is analysed.
/// </summary>
internal sealed class WasapiProcessLoopbackSource : IProcessAudioSource, IProcessAudioPacketCounters
{
    private const string VirtualProcessLoopbackDevice = "VAD\\Process_Loopback";
    private const int ActivationTypeProcessLoopback = 1;
    private const int LoopbackModeIncludeTargetProcessTree = 0;
    private const ushort VtBlob = 65;
    private const uint StreamFlags =
        0x80000000 | // AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
        0x08000000 | // AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY
        0x00020000 | // AUDCLNT_STREAMFLAGS_LOOPBACK
        0x00040000;  // AUDCLNT_STREAMFLAGS_EVENTCALLBACK
    private const uint BufferFlagsSilent = 0x2;
    private const long BufferDuration100Ns = 200_000;

    private readonly int _processId;
    private readonly ManualResetEventSlim _activated = new();
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;
    private Exception? _activationError;
    private int _disposed;
    private long _packets;
    private long _silentPackets;

    public WasapiProcessLoopbackSource(int processId)
    {
        _processId = processId;
    }

    public static bool IsSupported() => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public WaveFormat Format { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public event Action<float[], int>? SamplesAvailable;

    public event Action<Exception>? Faulted;

    public void Start()
    {
        // Activation and capture run on a dedicated MTA thread, independent of the UI thread.
        _thread = new Thread(CaptureThread) { IsBackground = true, Name = "Cadence process audio capture" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_activated.Wait(TimeSpan.FromSeconds(5)))
        {
            _stop.Cancel();
            throw new TimeoutException("Process audio capture activation timed out.");
        }

        if (_activationError is { } error)
        {
            throw new InvalidOperationException("Process audio capture could not be activated.", error);
        }
    }

    public (long Packets, long SilentPackets) TakePacketCounts() =>
        (Interlocked.Exchange(ref _packets, 0), Interlocked.Exchange(ref _silentPackets, 0));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        if (_thread is { } thread && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }
    }

    private void CaptureThread()
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        var paramsPtr = IntPtr.Zero;
        var propVariantPtr = IntPtr.Zero;
        var formatPtr = IntPtr.Zero;
        var activated = false;
        try
        {
            var activation = new ActivationParams
            {
                ActivationType = ActivationTypeProcessLoopback,
                TargetProcessId = (uint)_processId,
                Mode = LoopbackModeIncludeTargetProcessTree
            };
            paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
            Marshal.StructureToPtr(activation, paramsPtr, false);
            var blob = new PropVariantBlob { Vt = VtBlob, Size = (uint)Marshal.SizeOf<ActivationParams>(), Data = paramsPtr };
            propVariantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
            Marshal.StructureToPtr(blob, propVariantPtr, false);

            var handler = new CompletionHandler();
            ActivateAudioInterfaceAsync(VirtualProcessLoopbackDevice, typeof(IAudioClient).GUID, propVariantPtr, handler, out _);
            if (!handler.Done.Wait(TimeSpan.FromSeconds(4)))
            {
                throw new TimeoutException("ActivateAudioInterfaceAsync did not complete.");
            }

            Marshal.ThrowExceptionForHR(handler.Result);
            client = (IAudioClient)handler.Interface!;
            formatPtr = Marshal.AllocHGlobal(Marshal.SizeOf(Format));
            Marshal.StructureToPtr(Format, formatPtr, false);
            Marshal.ThrowExceptionForHR(client.Initialize(0, StreamFlags, BufferDuration100Ns, 0, formatPtr, IntPtr.Zero));
            using var packetReady = new AutoResetEvent(false);
            Marshal.ThrowExceptionForHR(client.SetEventHandle(packetReady.SafeWaitHandle.DangerousGetHandle()));
            Marshal.ThrowExceptionForHR(client.GetService(typeof(IAudioCaptureClient).GUID, out var service));
            capture = (IAudioCaptureClient)service;
            Marshal.ThrowExceptionForHR(client.Start());
            activated = true;
            _activated.Set();

            var channels = Format.Channels;
            var samples = new float[48000 * channels / 10];
            while (!_stop.IsCancellationRequested)
            {
                packetReady.WaitOne(100);
                while (!_stop.IsCancellationRequested)
                {
                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out var packetFrames));
                    if (packetFrames == 0)
                    {
                        break;
                    }

                    Marshal.ThrowExceptionForHR(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                    var count = (int)frames * channels;
                    if (samples.Length < count)
                    {
                        samples = new float[count];
                    }

                    Interlocked.Increment(ref _packets);
                    if ((flags & BufferFlagsSilent) != 0)
                    {
                        Interlocked.Increment(ref _silentPackets);
                        Array.Clear(samples, 0, count);
                    }
                    else
                    {
                        Marshal.Copy(data, samples, 0, count);
                    }

                    Marshal.ThrowExceptionForHR(capture.ReleaseBuffer(frames));
                    SamplesAvailable?.Invoke(samples, count);
                }
            }
        }
        catch (Exception exception)
        {
            if (!activated)
            {
                _activationError = exception;
                _activated.Set();
            }
            else if (!_stop.IsCancellationRequested)
            {
                Faulted?.Invoke(exception);
            }
        }
        finally
        {
            try
            {
                client?.Stop();
            }
            catch
            {
                // Releasing a capture that Windows already invalidated.
            }

            if (capture is not null) Marshal.ReleaseComObject(capture);
            if (client is not null) Marshal.ReleaseComObject(client);
            if (formatPtr != IntPtr.Zero) Marshal.FreeHGlobal(formatPtr);
            if (propVariantPtr != IntPtr.Zero) Marshal.FreeHGlobal(propVariantPtr);
            if (paramsPtr != IntPtr.Zero) Marshal.FreeHGlobal(paramsPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int Mode;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariantBlob
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public uint Size;
        [FieldOffset(16)] public IntPtr Data;
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService([MarshalAs(UnmanagedType.LPStruct)] Guid interfaceId, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        public ManualResetEventSlim Done { get; } = new();
        public int Result { get; private set; }
        public object? Interface { get; private set; }

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            operation.GetActivateResult(out var result, out var activatedInterface);
            Result = result;
            Interface = activatedInterface;
            Done.Set();
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid interfaceId,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);
}
