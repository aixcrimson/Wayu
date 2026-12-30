using NAudio.CoreAudioApi;
using System.Windows.Threading;

namespace Wayu;

internal sealed class AudioDeviceWatcher : IDisposable
{
    readonly MMDeviceEnumerator devices = new();
    readonly MMDeviceNotificationClient client;

    internal AudioDeviceWatcher(Action signal)
    {
        try
        {
            client = devices.CreateNotificationClient(false);
            client.DeviceAdded += (_, _) => signal();
            client.DeviceRemoved += (_, _) => signal();
            client.DeviceStateChanged += (_, _) => signal();
            client.DefaultDeviceChanged += (_, _) => signal();
        }
        catch { devices.Dispose(); throw; }
    }

    public void Dispose()
    {
        try { client.Dispose(); }
        finally { devices.Dispose(); }
    }
}

public partial class MainWindow
{
    AudioDeviceWatcher? deviceWatcher;
    readonly DispatcherTimer deviceDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };
    volatile bool devicesClosed;
    int deviceRefreshQueued;

    internal void NotifyDeviceChange()
    {
        if (devicesClosed || Interlocked.Exchange(ref deviceRefreshQueued, 1) != 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref deviceRefreshQueued, 0);
            if (devicesClosed || closing) return;
            deviceDelay.Stop();
            deviceDelay.Start();
        });
    }

    void RefreshChangedDevices(object? sender, EventArgs e)
    {
        if (running != null || applyingSar || routeChanging || driverInstalling || VoiceBusy || pendingDialog != null) return;
        deviceDelay.Stop();
        if (closing || devicesClosed) return;
        LoadDevices();
        ShowVoiceDevices(OutputDevices());
    }

    void StopDeviceWatcher()
    {
        devicesClosed = true;
        deviceDelay.Stop();
        try { deviceWatcher?.Dispose(); }
        catch (Exception ex) { appLog.Error("audio.devices_failed", ex); }
        deviceWatcher = null;
    }
}
