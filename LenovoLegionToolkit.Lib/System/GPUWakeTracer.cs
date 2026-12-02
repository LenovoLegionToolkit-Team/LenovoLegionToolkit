using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Utils;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.Etw;

namespace LenovoLegionToolkit.Lib.System;

public static class GPUWakeTracer
{
    private const string SessionName = "LLT_GPUWakeTrace";
    private static readonly Guid SessionGuid = new("6E6C6C74-6467-7075-7761-6B6574726163");
    private static readonly Guid KernelPowerProviderGuid = new("331C3B3A-2005-44C2-AC5E-77220C37D6B4");
    private static readonly Guid DxgKrnlProviderGuid = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    private const ulong PoPerformanceKeyword = 0x8UL;
    private const ulong DxgKrnlBaseKeyword = 0x1UL;
    private const ulong DxgKrnlPowerKeyword = 0x200UL;
    private const ushort IrpStartEventId = 7;
    private const ushort DpiReportAdapterEventId = 110;
    private const ushort NodePerfDataEventId = 468;
    private const uint NvidiaVendorId = 0x10DEU;
    private const uint DevicePowerStateType = 1;
    private const byte IrpMnSetPower = 2;
    private const byte PowerDeviceD0 = 0;
    private const long DxgQueryDebounceTicks = 5_000_000L;

    private static readonly SemaphoreSlim CaptureGate = new(1, 1);
    private static readonly int CurrentPid = Environment.ProcessId;
    private static ConcurrentDictionary<int, (string Name, string? Path, int Count, DateTime LastSeenUtc)>? _activeHits;
    private static ConcurrentDictionary<ulong, byte>? _nvidiaAdapters;
    private static ConcurrentDictionary<int, long>? _dxgQueryTimestamps;
    private static int _adapterReadyFlag;

    public static async Task<IReadOnlyList<GPUTransientWakeProcess>> DetectWakeProcessesAsync(
        TimeSpan duration,
        CancellationToken cancellationToken = default)
    {
        if (!await CaptureGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        try
        {
            return await Task.Run(() => RunRealtimeCapture(duration, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return [];
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"ETW GPU wake detection failed.", ex);
            return [];
        }
        finally
        {
            CaptureGate.Release();
        }
    }

    private static unsafe IReadOnlyList<GPUTransientWakeProcess> RunRealtimeCapture(TimeSpan duration, CancellationToken cancellationToken)
    {
        StopExistingSession();

        var hits = new ConcurrentDictionary<int, (string Name, string? Path, int Count, DateTime LastSeenUtc)>();
        var nvidiaAdapters = new ConcurrentDictionary<ulong, byte>();
        var dxgQueryTimestamps = new ConcurrentDictionary<int, long>();

        Volatile.Write(ref _activeHits, hits);
        Volatile.Write(ref _nvidiaAdapters, nvidiaAdapters);
        Volatile.Write(ref _dxgQueryTimestamps, dxgQueryTimestamps);
        Volatile.Write(ref _adapterReadyFlag, 0);

        var sessionNameBytes = (SessionName.Length + 1) * sizeof(char);
        var propsSize = sizeof(EVENT_TRACE_PROPERTIES) + sessionNameBytes;
        var propsMem = NativeMemory.AllocZeroed((nuint)propsSize);
        var sessionStarted = false;
        ulong sessionHandle = 0;
        PROCESSTRACE_HANDLE traceHandle = default;

        try
        {
            var props = (EVENT_TRACE_PROPERTIES*)propsMem;
            props->Wnode.BufferSize = (uint)propsSize;
            props->Wnode.Flags = PInvoke.WNODE_FLAG_TRACED_GUID;
            props->Wnode.ClientContext = 1;
            props->Wnode.Guid = SessionGuid;
            props->LogFileMode = PInvoke.EVENT_TRACE_REAL_TIME_MODE;
            props->BufferSize = 64;
            props->MinimumBuffers = 4;
            props->MaximumBuffers = 16;
            props->FlushTimer = 1;
            props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);

            var startErr = PInvoke.StartTrace(out sessionHandle, SessionName, ref *props);
            if (startErr != (uint)WIN32_ERROR.ERROR_SUCCESS)
            {
                Log.Instance.Trace($"StartTrace failed with error {startErr}.");
                return [];
            }

            sessionStarted = true;
            var controlHandle = *(CONTROLTRACE_HANDLE*)&sessionHandle;

            try
            {
                fixed (char* loggerNamePtr = SessionName)
                {
                    var logfile = new EVENT_TRACE_LOGFILEW
                    {
                        LoggerName = new PWSTR(loggerNamePtr),
                        Anonymous1 = { ProcessTraceMode = PInvoke.PROCESS_TRACE_MODE_REAL_TIME | PInvoke.PROCESS_TRACE_MODE_EVENT_RECORD },
                        Anonymous2 = { EventRecordCallback = &OnEventRecord }
                    };

                    traceHandle = PInvoke.OpenTrace(ref logfile);
                    if (traceHandle.Value == ulong.MaxValue)
                    {
                        Log.Instance.Trace($"OpenTrace failed with error {Marshal.GetLastWin32Error()}.");
                        return [];
                    }
                }

                var processTask = Task.Factory.StartNew(() =>
                {
                    var handleCopy = traceHandle;
                    PInvoke.ProcessTrace(new ReadOnlySpan<PROCESSTRACE_HANDLE>(&handleCopy, 1), null, null);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                var kernelPowerErr = PInvoke.EnableTraceEx2(
                    controlHandle,
                    KernelPowerProviderGuid,
                    (uint)ENABLECALLBACK_ENABLED_STATE.EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    4,
                    PoPerformanceKeyword,
                    0,
                    0,
                    null);

                if (kernelPowerErr != (uint)WIN32_ERROR.ERROR_SUCCESS)
                {
                    Log.Instance.Trace($"EnableTraceEx2 Kernel-Power failed with error {kernelPowerErr}.");
                }

                var dxgEnableErr = PInvoke.EnableTraceEx2(
                    controlHandle,
                    DxgKrnlProviderGuid,
                    (uint)ENABLECALLBACK_ENABLED_STATE.EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    5,
                    DxgKrnlBaseKeyword | DxgKrnlPowerKeyword,
                    0,
                    0,
                    null);

                if (dxgEnableErr == (uint)WIN32_ERROR.ERROR_SUCCESS)
                {
                    PInvoke.EnableTraceEx2(
                        controlHandle,
                        DxgKrnlProviderGuid,
                        (uint)ENABLECALLBACK_ENABLED_STATE.EVENT_CONTROL_CODE_CAPTURE_STATE,
                        5,
                        DxgKrnlBaseKeyword | DxgKrnlPowerKeyword,
                        0,
                        0,
                        null);

                    var deadline = Environment.TickCount64 + 350;
                    while (Volatile.Read(ref _adapterReadyFlag) == 0 && Environment.TickCount64 < deadline)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        Thread.Sleep(25);
                    }

                    PInvoke.EnableTraceEx2(
                        controlHandle,
                        DxgKrnlProviderGuid,
                        (uint)ENABLECALLBACK_ENABLED_STATE.EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                        5,
                        DxgKrnlPowerKeyword,
                        0,
                        0,
                        null);
                }
                else
                {
                    Log.Instance.Trace($"EnableTraceEx2 DxgKrnl failed with error {dxgEnableErr}.");
                }

                if (cancellationToken.IsCancellationRequested || (kernelPowerErr != (uint)WIN32_ERROR.ERROR_SUCCESS && dxgEnableErr != (uint)WIN32_ERROR.ERROR_SUCCESS))
                {
                    return [];
                }

                using var timerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timerCts.CancelAfter(duration);
                try
                {
                    Task.Delay(Timeout.InfiniteTimeSpan, timerCts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { /* Ignore */ }

                StopSession(controlHandle, props, propsSize);
                sessionStarted = false;

                processTask.Wait(TimeSpan.FromSeconds(2));
            }
            finally
            {
                if (traceHandle.Value != 0 && traceHandle.Value != ulong.MaxValue)
                {
                    PInvoke.CloseTrace(traceHandle);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _activeHits, null);
            Volatile.Write(ref _nvidiaAdapters, null);
            Volatile.Write(ref _dxgQueryTimestamps, null);
            Volatile.Write(ref _adapterReadyFlag, 0);

            if (sessionStarted)
            {
                var fallbackHandle = *(CONTROLTRACE_HANDLE*)&sessionHandle;
                StopSession(fallbackHandle, (EVENT_TRACE_PROPERTIES*)propsMem, propsSize);
            }

            NativeMemory.Free(propsMem);
        }

        return hits
            .OrderByDescending(kv => kv.Value.Count)
            .ThenByDescending(kv => kv.Value.LastSeenUtc)
            .Select(kv => new GPUTransientWakeProcess(kv.Key, kv.Value.Name, kv.Value.Path, kv.Value.Count, kv.Value.LastSeenUtc))
            .ToList();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void OnEventRecord(EVENT_RECORD* record)
    {
        try
        {
            var hits = Volatile.Read(ref _activeHits);
            if (hits is null || record is null)
            {
                return;
            }

            var providerId = record->EventHeader.ProviderId;
            var eventId = record->EventHeader.EventDescriptor.Id;

            if (providerId.Equals(KernelPowerProviderGuid))
            {
                if (eventId != IrpStartEventId)
                {
                    return;
                }

                if (!TryParseSetD0Instance(record, out var instanceName))
                {
                    return;
                }

                if (!IsTargetNvidiaPnpInstance(instanceName))
                {
                    return;
                }

                RecordPidHit(hits, record->EventHeader.ProcessId);
                return;
            }

            if (!providerId.Equals(DxgKrnlProviderGuid))
            {
                return;
            }

            var adapters = Volatile.Read(ref _nvidiaAdapters);
            if (adapters is null)
            {
                return;
            }

            if (eventId == DpiReportAdapterEventId)
            {
                if (TryParseNvidiaAdapterHandle(record, out var adapterHandle))
                {
                    adapters.TryAdd(adapterHandle, 0);
                    Volatile.Write(ref _adapterReadyFlag, 1);
                }

                return;
            }

            if (eventId != NodePerfDataEventId)
            {
                return;
            }

            if (!TryReadPointer(record, out var targetAdapter) || !adapters.ContainsKey(targetAdapter))
            {
                return;
            }

            var pid = unchecked((int)record->EventHeader.ProcessId);
            if (pid <= 4 || pid == CurrentPid)
            {
                return;
            }

            var timestamps = Volatile.Read(ref _dxgQueryTimestamps);
            if (timestamps is not null && !ShouldCountDxgQuery(timestamps, pid, record->EventHeader.TimeStamp))
            {
                return;
            }

            RecordPidHit(hits, record->EventHeader.ProcessId);
        }
        catch { /* Ignore */ }
    }

    private static void RecordPidHit(
        ConcurrentDictionary<int, (string Name, string? Path, int Count, DateTime LastSeenUtc)> hits,
        uint rawPid)
    {
        var pid = unchecked((int)rawPid);
        if (pid <= 4 || pid == CurrentPid)
        {
            return;
        }

        var now = DateTime.UtcNow;
        hits.AddOrUpdate(pid,
            static (id, ts) =>
            {
                var (name, path) = ResolveProcessInfo(id);
                return (name, path, 1, ts);
            },
            static (_, existing, ts) => (existing.Name, existing.Path, existing.Count + 1, ts),
            now);
    }

    private static bool ShouldCountDxgQuery(ConcurrentDictionary<int, long> timestamps, int pid, long timestamp)
    {
        while (true)
        {
            if (!timestamps.TryGetValue(pid, out var lastTimestamp))
            {
                if (timestamps.TryAdd(pid, timestamp))
                {
                    return true;
                }

                continue;
            }

            if (timestamp >= lastTimestamp && timestamp - lastTimestamp < DxgQueryDebounceTicks)
            {
                return false;
            }

            if (timestamps.TryUpdate(pid, timestamp, lastTimestamp))
            {
                return true;
            }
        }
    }

    private static unsafe bool TryReadPointer(EVENT_RECORD* record, out ulong pointer)
    {
        pointer = 0;
        var data = (byte*)record->UserData;
        var ptrSize = IntPtr.Size;
        if (data is null || record->UserDataLength < ptrSize)
        {
            return false;
        }

        pointer = ptrSize == 8
            ? Unsafe.ReadUnaligned<ulong>(data)
            : Unsafe.ReadUnaligned<uint>(data);

        return pointer != 0;
    }

    private static unsafe bool TryParseNvidiaAdapterHandle(EVENT_RECORD* record, out ulong adapterHandle)
    {
        adapterHandle = 0;
        var data = (byte*)record->UserData;
        var len = record->UserDataLength;
        var ptrSize = IntPtr.Size;
        if (data is null || len < ptrSize + 4)
        {
            return false;
        }

        adapterHandle = ptrSize == 8
            ? Unsafe.ReadUnaligned<ulong>(data)
            : Unsafe.ReadUnaligned<uint>(data);

        if (adapterHandle == 0)
        {
            return false;
        }

        var configSpaceSize = Unsafe.ReadUnaligned<uint>(data + ptrSize);
        if (configSpaceSize > 65536)
        {
            return false;
        }

        var vendorOffset = ptrSize + 4 + (int)configSpaceSize + 16;
        if (vendorOffset + 4 > len)
        {
            return false;
        }

        var vendorId = Unsafe.ReadUnaligned<uint>(data + vendorOffset);
        return vendorId == NvidiaVendorId;
    }

    private static unsafe bool TryParseSetD0Instance(EVENT_RECORD* record, out string instanceName)
    {
        instanceName = string.Empty;
        var data = (byte*)record->UserData;
        var len = record->UserDataLength;
        var ptrSize = IntPtr.Size;

        var minHeader = ptrSize + 4 + 1 + ptrSize + 2;
        if (data is null || len < minHeader)
        {
            return false;
        }

        var offset = ptrSize;
        var powerStateType = Unsafe.ReadUnaligned<uint>(data + offset);
        offset += 4;
        if (powerStateType != DevicePowerStateType)
        {
            return false;
        }

        var minorFunction = *(data + offset);
        offset += 1;
        if (minorFunction != IrpMnSetPower)
        {
            return false;
        }

        offset += ptrSize;
        var charCount = Unsafe.ReadUnaligned<ushort>(data + offset);
        offset += 2;

        var byteCount = charCount * sizeof(char);
        if (charCount == 0 || offset + byteCount > len)
        {
            return false;
        }

        if (record->EventHeader.EventDescriptor.Version >= 1)
        {
            if (offset + byteCount + 1 > len)
            {
                return false;
            }

            var targetPowerState = *(data + offset + byteCount);
            if (targetPowerState != PowerDeviceD0)
            {
                return false;
            }
        }

        instanceName = new string((char*)(data + offset), 0, charCount);
        return true;
    }

    private static bool IsTargetNvidiaPnpInstance(string instanceName) =>
        instanceName.StartsWith(@"PCI\VEN_10DE", StringComparison.OrdinalIgnoreCase)
        || instanceName.StartsWith(@"HDAUDIO\FUNC_01&VEN_10DE", StringComparison.OrdinalIgnoreCase);

    private static (string Name, string? Path) ResolveProcessInfo(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return (proc.ProcessName, proc.GetFileName());
        }
        catch
        {
            return ($"PID {pid}", null);
        }
    }

    private static unsafe void StopExistingSession()
    {
        var size = sizeof(EVENT_TRACE_PROPERTIES) + (SessionName.Length + 1) * sizeof(char);
        var mem = NativeMemory.AllocZeroed((nuint)size);
        try
        {
            var props = (EVENT_TRACE_PROPERTIES*)mem;
            props->Wnode.BufferSize = (uint)size;
            fixed (char* namePtr = SessionName)
            {
                PInvoke.ControlTrace(default, namePtr, props, EVENT_TRACE_CONTROL.EVENT_TRACE_CONTROL_STOP);
            }
        }
        finally
        {
            NativeMemory.Free(mem);
        }
    }

    private static unsafe void StopSession(CONTROLTRACE_HANDLE sessionHandle, EVENT_TRACE_PROPERTIES* props, int propsSize)
    {
        NativeMemory.Clear(props, (nuint)propsSize);
        props->Wnode.BufferSize = (uint)propsSize;
        props->LoggerNameOffset = (uint)sizeof(EVENT_TRACE_PROPERTIES);
        PInvoke.ControlTrace(sessionHandle, (PCWSTR)null, props, EVENT_TRACE_CONTROL.EVENT_TRACE_CONTROL_STOP);
    }
}
