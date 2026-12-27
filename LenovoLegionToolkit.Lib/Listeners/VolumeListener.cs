using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.SoftwareDisabler;
using LenovoLegionToolkit.Lib.Utils;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace LenovoLegionToolkit.Lib.Listeners;

public class VolumeListener(
    PowerStateListener powerStateListener,
    SessionLockUnlockListener sessionLockUnlockListener,
    FnKeysDisabler fnKeysDisabler)
    : IListener<VolumeListener.ChangedEventArgs>, IMMNotificationClient, IDisposable
{
    public class ChangedEventArgs(bool speakerMute) : EventArgs
    {
        public bool SpeakerMute { get; } = speakerMute;
    }

    public event EventHandler<ChangedEventArgs>? Changed;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _muteStateLock = new();
    private MMDeviceEnumerator? _enumerator;

    private MMDevice? _speakerDevice;
    private AudioEndpointVolume? _speakerVolume;
    private bool? _lastMuteState;

    private MMDevice? _microphoneDevice;
    private AudioEndpointVolume? _microphoneVolume;
    private bool? _lastMicrophoneMuteState;

    private bool _started;
    private bool _disposed;

    public async Task StartAsync()
    {
        if (_started || _disposed)
            return;

        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);

            powerStateListener.Changed += PowerStateListener_Changed;
            sessionLockUnlockListener.Changed += SessionLockUnlockListener_Changed;
            fnKeysDisabler.OnRefreshed += FnKeysDisabler_OnRefreshed;

            _started = true;

            await SyncAllDevicesAsync(forceResubscribe: true, forceLedSync: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener start failed: {ex.Message}", ex);
        }
    }

    public async Task StopAsync()
    {
        if (!_started)
            return;

        _started = false;

        powerStateListener.Changed -= PowerStateListener_Changed;
        sessionLockUnlockListener.Changed -= SessionLockUnlockListener_Changed;
        fnKeysDisabler.OnRefreshed -= FnKeysDisabler_OnRefreshed;

        try
        {
            await _initLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            UnsubscribeSpeakerDevice();
            UnsubscribeMicrophoneDevice();

            if (_enumerator != null)
            {
                _enumerator.UnregisterEndpointNotificationCallback(this);
                _enumerator.Dispose();
                _enumerator = null;
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener stop error: {ex.Message}", ex);
        }
        finally
        {
            try { _initLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public Task SyncLedAsync() => RunUnderLockAsync(() => SyncAllDevicesInternalAsync(forceResubscribe: false, forceLedSync: true));

    public async Task NotifyAsync(bool speakerMute)
    {
        await OnChangedAsync(speakerMute).ConfigureAwait(false);
    }

    protected virtual Task OnChangedAsync(bool speakerMute)
    {
        RaiseChanged(speakerMute);
        return Task.CompletedTask;
    }

    protected void RaiseChanged(bool speakerMute)
    {
        Changed?.Invoke(this, new ChangedEventArgs(speakerMute));
    }

    private void PowerStateListener_Changed(object? sender, PowerStateListener.ChangedEventArgs e)
    {
        if (e.PowerStateEvent != PowerStateEvent.Resume)
            return;

        ScheduleSync(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            await SyncAllDevicesInternalAsync(forceResubscribe: true, forceLedSync: true).ConfigureAwait(false);
        });
    }

    private void SessionLockUnlockListener_Changed(object? sender, SessionLockUnlockListener.ChangedEventArgs e)
    {
        if (e.Locked)
            return;

        ScheduleSync(() => SyncAllDevicesInternalAsync(forceResubscribe: false, forceLedSync: true));
    }

    private void FnKeysDisabler_OnRefreshed(object? sender, AbstractSoftwareDisabler.AbstractSoftwareDisablerEventArgs e)
    {
        if (e.Status != SoftwareStatus.Disabled)
            return;

        ScheduleSync(() => SyncAllDevicesInternalAsync(forceResubscribe: false, forceLedSync: true));
    }

    private async void OnSpeakerVolumeNotification(AudioVolumeNotificationData data)
    {
        try
        {
            Log.Instance.Trace($"VolumeListener speaker notification: muted={data.Muted}, lastMute={_lastMuteState}");

            var sourceDevice = _speakerDevice;
            if (sourceDevice == null)
                return;

            lock (_muteStateLock)
            {
                if (_lastMuteState == data.Muted)
                    return;

                _lastMuteState = data.Muted;
            }

            if (sourceDevice != _speakerDevice)
                return;

            await SpecialKeyLedHelper.SetLedAsync(data.Muted ? SpecialKeyLedState.SpeakerOn : SpecialKeyLedState.SpeakerOff).ConfigureAwait(false);

            await OnChangedAsync(data.Muted).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener speaker notification error: {ex.Message}", ex);
        }
    }

    private async void OnMicrophoneVolumeNotification(AudioVolumeNotificationData data)
    {
        try
        {
            Log.Instance.Trace($"VolumeListener microphone notification: muted={data.Muted}, lastMute={_lastMicrophoneMuteState}");

            var sourceDevice = _microphoneDevice;
            if (sourceDevice == null)
                return;

            lock (_muteStateLock)
            {
                if (_lastMicrophoneMuteState == data.Muted)
                    return;

                _lastMicrophoneMuteState = data.Muted;
            }

            if (sourceDevice != _microphoneDevice)
                return;

            await SpecialKeyLedHelper.SetLedAsync(data.Muted ? SpecialKeyLedState.MicrophoneOn : SpecialKeyLedState.MicrophoneOff).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener microphone notification error: {ex.Message}", ex);
        }
    }

    public void OnDefaultDeviceChanged(DataFlow dataFlow, Role deviceRole, string defaultDeviceId)
    {
        Log.Instance.Trace($"VolumeListener OnDefaultDeviceChanged: flow={dataFlow}, role={deviceRole}, id={defaultDeviceId}");

        if (dataFlow == DataFlow.Render)
        {
            if (deviceRole is not (Role.Multimedia or Role.Console))
                return;

            if (deviceRole == Role.Multimedia && !string.IsNullOrWhiteSpace(defaultDeviceId))
                ScheduleSync(() => SyncSpeakerDeviceInternalAsync(defaultDeviceId, forceResubscribe: false, forceLedSync: true));
            else
                ScheduleSync(() => SyncActiveSpeakerDeviceInternalAsync(forceResubscribe: false, forceLedSync: true));

            return;
        }

        if (dataFlow == DataFlow.Capture)
        {
            if (deviceRole is not (Role.Communications or Role.Multimedia or Role.Console))
                return;

            if (deviceRole == Role.Communications && !string.IsNullOrWhiteSpace(defaultDeviceId))
                ScheduleSync(() => SyncMicrophoneDeviceInternalAsync(defaultDeviceId, forceResubscribe: false, forceLedSync: true));
            else
                ScheduleSync(() => SyncActiveMicrophoneDeviceInternalAsync(forceResubscribe: false, forceLedSync: true));
        }
    }

    public void OnDeviceAdded(string deviceId)
    {
        Log.Instance.Trace($"VolumeListener OnDeviceAdded: id={deviceId}");
        HandleDeviceNotification(deviceId, forceResubscribe: false);
    }

    public void OnDeviceRemoved(string deviceId)
    {
        Log.Instance.Trace($"VolumeListener OnDeviceRemoved: id={deviceId}");

        if (_speakerDevice?.ID == deviceId)
        {
            Log.Instance.Trace($"VolumeListener: tracked speaker device removed, syncing to active device.");
            ScheduleSync(() => SyncActiveSpeakerDeviceInternalAsync(forceResubscribe: true, forceLedSync: true));
        }

        if (_microphoneDevice?.ID == deviceId)
        {
            Log.Instance.Trace($"VolumeListener: tracked microphone device removed, syncing to active device.");
            ScheduleSync(() => SyncActiveMicrophoneDeviceInternalAsync(forceResubscribe: true, forceLedSync: true));
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        Log.Instance.Trace($"VolumeListener OnDeviceStateChanged: id={deviceId}, state={newState}");

        var isTrackedDevice = _speakerDevice?.ID == deviceId || _microphoneDevice?.ID == deviceId;
        HandleDeviceNotification(deviceId, forceResubscribe: isTrackedDevice);
    }

    public void OnPropertyValueChanged(string deviceId, PropertyKey propertyKey)
    {
    }

    private void HandleDeviceNotification(string deviceId, bool forceResubscribe)
    {
        try
        {
            var device = _enumerator?.GetDevice(deviceId);
            if (device == null)
            {
                Log.Instance.Trace($"VolumeListener: GetDevice({deviceId}) returned null on notification, syncing all devices to be safe.");
                ScheduleSync(() => SyncAllDevicesInternalAsync(forceResubscribe, forceLedSync: true));
                return;
            }

            var flow = device.DataFlow;
            device.Dispose();

            if (flow == DataFlow.Render)
                ScheduleSync(() => SyncActiveSpeakerDeviceInternalAsync(forceResubscribe, forceLedSync: true));
            else if (flow == DataFlow.Capture)
                ScheduleSync(() => SyncActiveMicrophoneDeviceInternalAsync(forceResubscribe, forceLedSync: true));
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener HandleDeviceNotification error: {ex.Message}", ex);
        }
    }

    private void ScheduleSync(Func<Task> syncAction)
    {
        _ = RunUnderLockAsync(syncAction);
    }

    private Task RunUnderLockAsync(Func<Task> syncAction) => Task.Run(async () =>
    {
        if (!_started || _disposed)
            return;

        try
        {
            await _initLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (!_started || _disposed)
                return;

            await syncAction().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener sync error: {ex.Message}", ex);
        }
        finally
        {
            try { _initLock.Release(); } catch (ObjectDisposedException) { }
        }
    });

    private Task SyncAllDevicesAsync(bool forceResubscribe, bool forceLedSync) =>
        RunUnderLockAsync(() => SyncAllDevicesInternalAsync(forceResubscribe, forceLedSync));

    private async Task SyncAllDevicesInternalAsync(bool forceResubscribe, bool forceLedSync)
    {
        await SyncActiveSpeakerDeviceInternalAsync(forceResubscribe, forceLedSync).ConfigureAwait(false);
        await SyncActiveMicrophoneDeviceInternalAsync(forceResubscribe, forceLedSync).ConfigureAwait(false);
    }

    private async Task SyncActiveSpeakerDeviceInternalAsync(bool forceResubscribe, bool forceLedSync)
    {
        var enumerator = _enumerator;
        if (enumerator == null)
            return;

        var device = TryGetDefaultDevice(enumerator, DataFlow.Render, [Role.Multimedia, Role.Console]);
        if (device == null)
        {
            await ClearTrackedSpeakerDeviceAsync().ConfigureAwait(false);
            return;
        }

        await SubscribeToSpeakerDeviceAsync(device, forceResubscribe, forceLedSync).ConfigureAwait(false);
    }

    private async Task SyncSpeakerDeviceInternalAsync(string deviceId, bool forceResubscribe, bool forceLedSync)
    {
        var enumerator = _enumerator;
        if (enumerator == null)
            return;

        var device = TryGetActiveDeviceById(enumerator, deviceId);
        if (device == null)
        {
            await SyncActiveSpeakerDeviceInternalAsync(forceResubscribe, forceLedSync).ConfigureAwait(false);
            return;
        }

        await SubscribeToSpeakerDeviceAsync(device, forceResubscribe, forceLedSync).ConfigureAwait(false);
    }

    private async Task SyncActiveMicrophoneDeviceInternalAsync(bool forceResubscribe, bool forceLedSync)
    {
        var enumerator = _enumerator;
        if (enumerator == null)
            return;

        var device = TryGetDefaultDevice(enumerator, DataFlow.Capture, [Role.Communications, Role.Multimedia, Role.Console]);
        if (device == null)
        {
            await ClearTrackedMicrophoneDeviceAsync().ConfigureAwait(false);
            return;
        }

        await SubscribeToMicrophoneDeviceAsync(device, forceResubscribe, forceLedSync).ConfigureAwait(false);
    }

    private async Task SyncMicrophoneDeviceInternalAsync(string deviceId, bool forceResubscribe, bool forceLedSync)
    {
        var enumerator = _enumerator;
        if (enumerator == null)
            return;

        var device = TryGetActiveDeviceById(enumerator, deviceId);
        if (device == null)
        {
            await SyncActiveMicrophoneDeviceInternalAsync(forceResubscribe, forceLedSync).ConfigureAwait(false);
            return;
        }

        await SubscribeToMicrophoneDeviceAsync(device, forceResubscribe, forceLedSync).ConfigureAwait(false);
    }

    private static MMDevice? TryGetActiveDeviceById(MMDeviceEnumerator enumerator, string deviceId)
    {
        try
        {
            var device = enumerator.GetDevice(deviceId);
            if (device != null && device.State == DeviceState.Active)
                return device;

            device?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener: GetDevice({deviceId}) failed: {ex.Message}, falling back to active device.");
        }

        return null;
    }

    private static MMDevice? TryGetDefaultDevice(MMDeviceEnumerator enumerator, DataFlow flow, Role[] roles)
    {
        foreach (var role in roles)
        {
            try
            {
                return enumerator.GetDefaultAudioEndpoint(flow, role);
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"VolumeListener: GetDefaultAudioEndpoint({flow}, {role}) failed: {ex.Message}");
            }
        }

        try
        {
            return enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active).FirstOrDefault();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener: EnumerateAudioEndPoints({flow}) failed: {ex.Message}");
            return null;
        }
    }

    private async Task SubscribeToSpeakerDeviceAsync(MMDevice device, bool forceResubscribe, bool forceLedSync)
    {
        if (!forceResubscribe && _speakerDevice?.ID == device.ID && _speakerVolume != null)
        {
            try
            {
                var currentMute = _speakerVolume.Mute;
                bool muteChanged;

                lock (_muteStateLock)
                {
                    muteChanged = _lastMuteState != currentMute;
                    _lastMuteState = currentMute;
                }

                if (forceLedSync || muteChanged)
                {
                    await SpecialKeyLedHelper.SetLedAsync(currentMute ? SpecialKeyLedState.SpeakerOn : SpecialKeyLedState.SpeakerOff).ConfigureAwait(false);
                }

                if (muteChanged)
                {
                    await OnChangedAsync(currentMute).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"VolumeListener: tracked speaker [{device.FriendlyName}] refresh failed, resubscribing: {ex.Message}");
                await SubscribeToSpeakerDeviceAsync(device, forceResubscribe: true, forceLedSync: true).ConfigureAwait(false);
                return;
            }

            device.Dispose();
            return;
        }

        var previousMute = _lastMuteState;

        AudioEndpointVolume volume;
        bool newMute;
        try
        {
            volume = device.AudioEndpointVolume;
            newMute = volume.Mute;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener: failed to read speaker mute state from [{device.FriendlyName}]: {ex.Message}");
            device.Dispose();
            return;
        }

        UnsubscribeSpeakerDevice();

        _speakerDevice = device;
        _speakerVolume = volume;

        lock (_muteStateLock)
        {
            _lastMuteState = newMute;
        }

        _speakerVolume.OnVolumeNotification += OnSpeakerVolumeNotification;
        Log.Instance.Trace($"VolumeListener speaker subscribed. [device={device.FriendlyName}, mute={newMute}, previousMute={previousMute}]");

        await SpecialKeyLedHelper.SetLedAsync(newMute ? SpecialKeyLedState.SpeakerOn : SpecialKeyLedState.SpeakerOff).ConfigureAwait(false);

        if (previousMute.HasValue && previousMute != newMute)
        {
            Log.Instance.Trace($"VolumeListener speaker mute state changed after sync. [old={previousMute}, new={newMute}]");
            await OnChangedAsync(newMute).ConfigureAwait(false);
        }
    }

    private async Task SubscribeToMicrophoneDeviceAsync(MMDevice device, bool forceResubscribe, bool forceLedSync)
    {
        if (!forceResubscribe && _microphoneDevice?.ID == device.ID && _microphoneVolume != null)
        {
            try
            {
                var currentMute = _microphoneVolume.Mute;
                bool muteChanged;

                lock (_muteStateLock)
                {
                    muteChanged = _lastMicrophoneMuteState != currentMute;
                    _lastMicrophoneMuteState = currentMute;
                }

                if (forceLedSync || muteChanged)
                {
                    await SpecialKeyLedHelper.SetLedAsync(currentMute ? SpecialKeyLedState.MicrophoneOn : SpecialKeyLedState.MicrophoneOff).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"VolumeListener: tracked microphone [{device.FriendlyName}] refresh failed, resubscribing: {ex.Message}");
                await SubscribeToMicrophoneDeviceAsync(device, forceResubscribe: true, forceLedSync: true).ConfigureAwait(false);
                return;
            }

            device.Dispose();
            return;
        }

        var previousMute = _lastMicrophoneMuteState;

        AudioEndpointVolume volume;
        bool newMute;
        try
        {
            volume = device.AudioEndpointVolume;
            newMute = volume.Mute;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"VolumeListener: failed to read microphone mute state from [{device.FriendlyName}]: {ex.Message}");
            device.Dispose();
            return;
        }

        UnsubscribeMicrophoneDevice();

        _microphoneDevice = device;
        _microphoneVolume = volume;

        lock (_muteStateLock)
        {
            _lastMicrophoneMuteState = newMute;
        }

        _microphoneVolume.OnVolumeNotification += OnMicrophoneVolumeNotification;
        Log.Instance.Trace($"VolumeListener microphone subscribed. [device={device.FriendlyName}, mute={newMute}, previousMute={previousMute}]");

        await SpecialKeyLedHelper.SetLedAsync(newMute ? SpecialKeyLedState.MicrophoneOn : SpecialKeyLedState.MicrophoneOff).ConfigureAwait(false);
    }

    private void UnsubscribeSpeakerDevice()
    {
        if (_speakerVolume != null)
        {
            try
            {
                _speakerVolume.OnVolumeNotification -= OnSpeakerVolumeNotification;
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"VolumeListener: failed to unsubscribe speaker notification: {ex.Message}");
            }

            _speakerVolume = null;
        }

        if (_speakerDevice != null)
        {
            Log.Instance.Trace($"VolumeListener unsubscribed from speaker: {_speakerDevice.FriendlyName}");
            _speakerDevice.Dispose();
            _speakerDevice = null;
        }
    }

    private void UnsubscribeMicrophoneDevice()
    {
        if (_microphoneVolume != null)
        {
            try
            {
                _microphoneVolume.OnVolumeNotification -= OnMicrophoneVolumeNotification;
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"VolumeListener: failed to unsubscribe microphone notification: {ex.Message}");
            }

            _microphoneVolume = null;
        }

        if (_microphoneDevice != null)
        {
            Log.Instance.Trace($"VolumeListener unsubscribed from microphone: {_microphoneDevice.FriendlyName}");
            _microphoneDevice.Dispose();
            _microphoneDevice = null;
        }
    }

    private async Task ClearTrackedSpeakerDeviceAsync()
    {
        if (_speakerDevice == null && _speakerVolume == null)
            return;

        UnsubscribeSpeakerDevice();

        lock (_muteStateLock)
        {
            _lastMuteState = null;
        }

        await SpecialKeyLedHelper.SetLedAsync(SpecialKeyLedState.SpeakerOff).ConfigureAwait(false);
        Log.Instance.Trace($"VolumeListener: no render devices, cleared tracked speaker device.");
    }

    private async Task ClearTrackedMicrophoneDeviceAsync()
    {
        if (_microphoneDevice == null && _microphoneVolume == null)
            return;

        UnsubscribeMicrophoneDevice();

        lock (_muteStateLock)
        {
            _lastMicrophoneMuteState = null;
        }

        await SpecialKeyLedHelper.SetLedAsync(SpecialKeyLedState.MicrophoneOff).ConfigureAwait(false);
        Log.Instance.Trace($"VolumeListener: no capture devices, cleared tracked microphone device.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopAsync().GetAwaiter().GetResult();
        _initLock.Dispose();
    }
}
