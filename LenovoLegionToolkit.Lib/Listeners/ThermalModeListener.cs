using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Listeners;

public class ThermalModeListener(
    WindowsPowerModeController windowsPowerModeController,
    WindowsPowerPlanController windowsPowerPlanController)
    : AbstractWMIListener<ThermalModeListener.ChangedEventArgs, ThermalModeState, int>(WMI.LenovoGameZoneThermalModeEvent.Listen)
{
    public class ChangedEventArgs(ThermalModeState state) : EventArgs
    {
        public ThermalModeState State { get; } = state;
    }

    private readonly ThreadSafeCounter _suppressCounter = new();

    protected override ThermalModeState GetValue(int value)
    {
        var state = (ThermalModeState)value;

        if (!Enum.IsDefined(state))
        {
            Log.Instance.Trace($"Unknown value received: {value}");

            state = ThermalModeState.Unknown;
        }

        return state;
    }

    protected override ChangedEventArgs GetEventArgs(ThermalModeState value) => new(value);

    protected override async Task OnChangedAsync(ThermalModeState state)
    {
        if (!_suppressCounter.Decrement())
        {
            Log.Instance.Trace($"Suppressed.");
            return;
        }

        Log.Instance.Trace($"ThermalModeListener.OnChangedAsync: state={state}");

        if (state == ThermalModeState.Unknown)
            return;

        var powerModeState = state switch
        {
            ThermalModeState.Quiet => PowerModeState.Quiet,
            ThermalModeState.Balance => PowerModeState.Balance,
            ThermalModeState.Performance => PowerModeState.Performance,
            ThermalModeState.Extreme => PowerModeState.Extreme,
            ThermalModeState.GodMode => PowerModeState.GodMode,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
        };

        Log.Instance.Trace($"ThermalModeListener mapping: ThermalMode={state} -> PowerMode={powerModeState}");

        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        if (!Compatibility.IsLegion(mi.LegionSeries))
            PowerModeNotificationPublisher.Publish(powerModeState);

        await windowsPowerModeController.SetPowerModeAsync(powerModeState, skipThrottle: true).ConfigureAwait(false);
        await windowsPowerPlanController.SetPowerPlanAsync(powerModeState, skipThrottle: true).ConfigureAwait(false);
    }

    public void SuppressNext()
    {
        Log.Instance.Trace($"Suppressing next...");

        _suppressCounter.Increment();
    }
}
