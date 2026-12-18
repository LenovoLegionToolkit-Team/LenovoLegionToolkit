using System.Collections.Generic;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Lib.Station.Services;

public interface ISensorOverrideProvider
{
    Task<int?> GetFanSpeedAsync(int fanId) => Task.FromResult<int?>(null);
    Task<int?> GetMaxFanSpeedAsync(int fanId) => Task.FromResult<int?>(null);
    Task<int?> GetCpuTemperatureAsync() => Task.FromResult<int?>(null);
    Task<int?> GetGpuTemperatureAsync() => Task.FromResult<int?>(null);
    Task<int?> GetMotherboardTemperatureAsync() => Task.FromResult<int?>(null);
}

public interface ISensorOverrideRegistry
{
    IReadOnlyList<ISensorOverrideProvider> Providers { get; }
    void Register(ISensorOverrideProvider provider);
    bool Unregister(ISensorOverrideProvider provider);
}
