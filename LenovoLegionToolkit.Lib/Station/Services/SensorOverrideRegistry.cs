using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace LenovoLegionToolkit.Lib.Station.Services;

public sealed class SensorOverrideRegistry : ISensorOverrideRegistry
{
    private readonly Lock _lock = new();
    private volatile ISensorOverrideProvider[] _providers = [];

    public IReadOnlyList<ISensorOverrideProvider> Providers => _providers;

    public void Register(ISensorOverrideProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        lock (_lock)
        {
            if (Array.IndexOf(_providers, provider) >= 0)
                return;

            _providers = [.. _providers, provider];
        }
    }

    public bool Unregister(ISensorOverrideProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        lock (_lock)
        {
            var index = Array.IndexOf(_providers, provider);
            if (index < 0)
                return false;

            _providers = [.. _providers.Take(index), .. _providers.Skip(index + 1)];
            return true;
        }
    }
}
