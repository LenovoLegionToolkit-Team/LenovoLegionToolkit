using System;
using System.IO;
using System.Management;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.AutoListeners;

public class InstanceStartedEventAutoAutoListener : AbstractAutoListener<InstanceStartedEventAutoAutoListener.ChangedEventArgs>
{
    public class ChangedEventArgs(int processId, int parentProcessId, string processName) : EventArgs
    {
        public int ProcessId { get; } = processId;
        public int ParentProcessId { get; } = parentProcessId;
        public string ProcessName { get; } = processName;
    }

    private ManagementEventWatcher? _watcher;

    protected override Task StartAsync()
    {
        try
        {
            var query = new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");

            _watcher = new ManagementEventWatcher(query);
            _watcher.EventArrived += Watcher_EventArrived;
            _watcher.Start();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to start process watcher.", ex);
        }

        return Task.CompletedTask;
    }

    protected override Task StopAsync()
    {
        if (_watcher != null)
        {
            try
            {
                _watcher.Stop();
                _watcher.Dispose();
            }
            catch { /* Ignore */ }
            _watcher = null;
        }

        return Task.CompletedTask;
    }

    private void Watcher_EventArrived(object sender, EventArrivedEventArgs e)
    {
        // This fires for every process started on the machine. The event object holds native WMI memory
        // (~240 KB) that the GC doesn't track, so release it right away. It must be ManagementBaseObject.Dispose():
        // a using statement would call Component.Dispose(), which doesn't release it (see WMI.cs).
        var newEvent = e.NewEvent;
        try
        {
            var processId = Convert.ToInt32(newEvent["ProcessID"]);
            var parentProcessId = Convert.ToInt32(newEvent["ParentProcessID"]);
            var processName = (string)newEvent["ProcessName"];

            var nameWithoutExt = Path.GetFileNameWithoutExtension(processName);

            RaiseChanged(new ChangedEventArgs(processId, parentProcessId, nameWithoutExt));
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Error processing process start event.", ex);
        }
        finally
        {
            newEvent.Dispose();
        }
    }
}