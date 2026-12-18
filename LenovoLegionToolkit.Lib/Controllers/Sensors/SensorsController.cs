using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Station.Services;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers.Sensors;

public class SensorsController(GPUController gpuController, ISensorOverrideRegistry sensorOverrides) : AbstractSensorsController(gpuController, sensorOverrides)
{
    private enum ValueSource
    {
        None,
        Capability,
        FanMethod
    }

    private enum MaxFanSpeedSource
    {
        FanTable,
        FanTestData
    }

    private readonly record struct FanTableEndpoint(int SensorId, int FanId);

    private sealed record Profile(
        FanTableEndpoint Cpu,
        FanTableEndpoint Gpu,
        FanTableEndpoint[] Required,
        SystemFanDefinition[] SystemFans,
        ValueSource TemperatureSource,
        ValueSource FanSpeedSource,
        MaxFanSpeedSource MaxFanSpeedSource,
        int CpuTemperatureSensorId,
        int GpuTemperatureSensorId,
        bool HasMotherboardTemperature);

    private static readonly Profile[] FanTableProfiles =
    [
        new(
            Cpu: new(4, 1),
            Gpu: new(5, 2),
            Required: [],
            SystemFans: [new(1, 4, CapabilityID.SystemCurrentFanSpeed, 1), new(5, 5, CapabilityID.ExtraSystemCurrentFanSpeed, 2)],
            TemperatureSource: ValueSource.Capability,
            FanSpeedSource: ValueSource.Capability,
            MaxFanSpeedSource: MaxFanSpeedSource.FanTable,
            CpuTemperatureSensorId: 0,
            GpuTemperatureSensorId: 0,
            HasMotherboardTemperature: true),
        new(
            Cpu: new(1, 1),
            Gpu: new(5, 2),
            Required: [],
            SystemFans: [new(4, 4, CapabilityID.SystemCurrentFanSpeed, 1)],
            TemperatureSource: ValueSource.Capability,
            FanSpeedSource: ValueSource.Capability,
            MaxFanSpeedSource: MaxFanSpeedSource.FanTable,
            CpuTemperatureSensorId: 0,
            GpuTemperatureSensorId: 0,
            HasMotherboardTemperature: true),
        new(
            Cpu: new(1, 1),
            Gpu: new(5, 2),
            Required: [new(4, 1)],
            SystemFans: [],
            TemperatureSource: ValueSource.Capability,
            FanSpeedSource: ValueSource.Capability,
            MaxFanSpeedSource: MaxFanSpeedSource.FanTable,
            CpuTemperatureSensorId: 0,
            GpuTemperatureSensorId: 0,
            HasMotherboardTemperature: true),
        new(
            Cpu: new(4, 1),
            Gpu: new(5, 2),
            Required: [],
            SystemFans: [],
            TemperatureSource: ValueSource.Capability,
            FanSpeedSource: ValueSource.Capability,
            MaxFanSpeedSource: MaxFanSpeedSource.FanTable,
            CpuTemperatureSensorId: 0,
            GpuTemperatureSensorId: 0,
            HasMotherboardTemperature: false),
        new(
            Cpu: new(3, 0),
            Gpu: new(4, 1),
            Required: [],
            SystemFans: [],
            TemperatureSource: ValueSource.FanMethod,
            FanSpeedSource: ValueSource.FanMethod,
            MaxFanSpeedSource: MaxFanSpeedSource.FanTable,
            CpuTemperatureSensorId: 3,
            GpuTemperatureSensorId: 4,
            HasMotherboardTemperature: false),
        new(
            Cpu: new(0, 0),
            Gpu: new(0, 1),
            Required: [],
            SystemFans: [],
            TemperatureSource: ValueSource.FanMethod,
            FanSpeedSource: ValueSource.FanMethod,
            MaxFanSpeedSource: MaxFanSpeedSource.FanTable,
            CpuTemperatureSensorId: 3,
            GpuTemperatureSensorId: 4,
            HasMotherboardTemperature: false)
    ];

    private static readonly Profile FanTestDataProfile = new(
        Cpu: new(0, 1),
        Gpu: new(0, 2),
        Required: [],
        SystemFans: [],
        TemperatureSource: ValueSource.None,
        FanSpeedSource: ValueSource.Capability,
        MaxFanSpeedSource: MaxFanSpeedSource.FanTestData,
        CpuTemperatureSensorId: 0,
        GpuTemperatureSensorId: 0,
        HasMotherboardTemperature: false);

    private readonly SemaphoreSlim _initSemaphore = new(1, 1);
    private Profile? _profile;
    private bool _initialized;

    protected override int CpuFanId => _profile?.Cpu.FanId ?? base.CpuFanId;
    protected override int GpuFanId => _profile?.Gpu.FanId ?? base.GpuFanId;
    protected override IReadOnlyList<SystemFanDefinition> SystemFanDefinitions => _profile?.SystemFans ?? [];

    public override async Task<bool> IsSupportedAsync()
    {
        await _initSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return _profile is not null;
            }

            Profile? fallback = null;
            foreach (var candidate in await GetCandidateProfilesAsync().ConfigureAwait(false))
            {
                var (fanSpeedOk, maxFanSpeedOk) = await ProbeProfileAsync(candidate).ConfigureAwait(false);
                if (!fanSpeedOk)
                {
                    continue;
                }

                if (maxFanSpeedOk)
                {
                    _profile = candidate;
                    _initialized = true;
                    return true;
                }

                if (candidate.MaxFanSpeedSource == MaxFanSpeedSource.FanTable)
                {
                    fallback ??= candidate;
                }
            }

            if (fallback is not null)
            {
                _profile = fallback;
                _initialized = true;
                return true;
            }

            _initialized = true;
            return false;
        }
        catch (Exception ex)
        {
            _profile = null;
            Log.Instance.Trace($"Error checking support. [type={GetType().Name}]", ex);
            return false;
        }
        finally
        {
            _initSemaphore.Release();
        }
    }

    public async Task<ISensorsController?> GetControllerAsync() =>
        await IsSupportedAsync().ConfigureAwait(false) ? this : null;

    public override async Task<SensorsData> GetDataAsync()
    {
        if (!await IsSupportedAsync().ConfigureAwait(false))
        {
            return SensorsData.Empty;
        }

        return await base.GetDataAsync().ConfigureAwait(false);
    }

    public override async Task<FanSpeedTable> GetFanSpeedsAsync()
    {
        if (!await IsSupportedAsync().ConfigureAwait(false))
        {
            return new FanSpeedTable(-1, -1, []);
        }

        return await base.GetFanSpeedsAsync().ConfigureAwait(false);
    }

    protected override Task<int> GetCpuCurrentTemperatureAsync() =>
        GetTemperatureAsync(GetProfile().TemperatureSource, CapabilityID.CpuCurrentTemperature, GetProfile().CpuTemperatureSensorId);

    protected override Task<int> GetGpuCurrentTemperatureAsync() =>
        GetTemperatureAsync(GetProfile().TemperatureSource, CapabilityID.GpuCurrentTemperature, GetProfile().GpuTemperatureSensorId);

    protected override async Task<int> GetMotherboardTemperatureAsync()
    {
        if (!GetProfile().HasMotherboardTemperature)
        {
            return -1;
        }

        try
        {
            var value = await GetCapabilityValueAsync(CapabilityID.MotherboardCurrentTemperature).ConfigureAwait(false);
            return value < 1 ? -1 : value;
        }
        catch
        {
            return -1;
        }
    }

    protected override Task<int> GetCpuCurrentFanSpeedAsync() =>
        GetFanSpeedAsync(GetProfile().FanSpeedSource, CapabilityID.CpuCurrentFanSpeed, GetProfile().Cpu.FanId);

    protected override Task<int> GetGpuCurrentFanSpeedAsync() =>
        GetFanSpeedAsync(GetProfile().FanSpeedSource, CapabilityID.GpuCurrentFanSpeed, GetProfile().Gpu.FanId);

    protected override Task<int> GetSystemFanSpeedAsync(SystemFanDefinition definition) =>
        GetFanSpeedAsync(GetProfile().FanSpeedSource, definition.SpeedCapability, definition.FanId);

    protected override Task<int> GetSystemFanMaxSpeedAsync(SystemFanDefinition definition) =>
        GetMaxFanSpeedAsync(GetProfile(), new FanTableEndpoint(definition.SensorId, definition.FanId));

    protected override Task<int> GetCpuMaxFanSpeedAsync() => GetMaxFanSpeedAsync(GetProfile(), GetProfile().Cpu);

    protected override Task<int> GetGpuMaxFanSpeedAsync() => GetMaxFanSpeedAsync(GetProfile(), GetProfile().Gpu);

    private static async Task<IReadOnlyList<Profile>> GetCandidateProfilesAsync()
    {
        var candidates = new List<Profile>();

        try
        {
            var data = await WMI.LenovoFanTableData.ReadAsync().ConfigureAwait(false);
            var endpoints = data.Select(item => new FanTableEndpoint(item.sensorId, item.fanId)).ToHashSet();
            candidates.AddRange(SelectFanTableProfiles(endpoints));
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to read fan table profiles.", ex);
        }

        if (await HasFanTestDataAsync().ConfigureAwait(false))
        {
            candidates.Add(FanTestDataProfile);
        }

        return candidates;
    }

    private static IEnumerable<Profile> SelectFanTableProfiles(HashSet<FanTableEndpoint> endpoints)
    {
        foreach (var profile in FanTableProfiles)
        {
            if (!GetRequiredEndpoints(profile).All(endpoints.Contains))
            {
                continue;
            }

            var systemFans = profile.SystemFans
                .Where(fan => endpoints.Contains(new FanTableEndpoint(fan.SensorId, fan.FanId)))
                .ToArray();

            if (profile.SystemFans.Length > 0 && systemFans.Length == 0)
            {
                continue;
            }

            yield return profile with { SystemFans = systemFans };
        }
    }

    private static async Task<(bool FanSpeedOk, bool MaxFanSpeedOk)> ProbeProfileAsync(Profile profile)
    {
        try
        {
            var cpuSpeed = await GetFanSpeedAsync(profile.FanSpeedSource, CapabilityID.CpuCurrentFanSpeed, profile.Cpu.FanId).ConfigureAwait(false);
            var gpuSpeed = await GetFanSpeedAsync(profile.FanSpeedSource, CapabilityID.GpuCurrentFanSpeed, profile.Gpu.FanId).ConfigureAwait(false);
            if (cpuSpeed < 0 && gpuSpeed < 0)
            {
                return (false, false);
            }

            var cpuMax = await GetMaxFanSpeedAsync(profile, profile.Cpu).ConfigureAwait(false);
            var gpuMax = await GetMaxFanSpeedAsync(profile, profile.Gpu).ConfigureAwait(false);
            return (true, cpuMax > 0 || gpuMax > 0);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace(
                $"Profile probe failed. [fanSpeedSource={profile.FanSpeedSource}, maxFanSpeedSource={profile.MaxFanSpeedSource}]",
                ex);
            return (false, false);
        }
    }

    private static async Task<bool> HasFanTestDataAsync()
    {
        try
        {
            return await WMI.LenovoFanTestData.ExistsAsync(FanTestDataProfile.Cpu.FanId).ConfigureAwait(false) ||
                   await WMI.LenovoFanTestData.ExistsAsync(FanTestDataProfile.Gpu.FanId).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<int> GetTemperatureAsync(ValueSource source, CapabilityID capabilityId, int sensorId)
    {
        try
        {
            var value = source switch
            {
                ValueSource.None => -1,
                ValueSource.Capability => await WMI.LenovoOtherMethod.GetFeatureValueAsync(capabilityId).ConfigureAwait(false),
                ValueSource.FanMethod => await WMI.LenovoFanMethod.FanGetCurrentSensorTemperatureAsync(sensorId).ConfigureAwait(false),
                _ => -1
            };

            return value < 1 ? -1 : value;
        }
        catch
        {
            return -1;
        }
    }

    private static Task<int> GetFanSpeedAsync(ValueSource source, CapabilityID capabilityId, int fanId) => source switch
    {
        ValueSource.Capability => WMI.LenovoOtherMethod.GetFeatureValueAsync(capabilityId),
        ValueSource.FanMethod => WMI.LenovoFanMethod.FanGetCurrentFanSpeedAsync(fanId),
        _ => Task.FromResult(-1)
    };

    private static Task<int> GetCapabilityValueAsync(CapabilityID capabilityId) =>
        WMI.LenovoOtherMethod.GetFeatureValueAsync(capabilityId);

    private static Task<int> GetMaxFanSpeedAsync(Profile profile, FanTableEndpoint endpoint) => profile.MaxFanSpeedSource switch
    {
        MaxFanSpeedSource.FanTable => WMI.LenovoFanMethod.GetFanMaxSpeedAsync(endpoint.SensorId, endpoint.FanId),
        MaxFanSpeedSource.FanTestData => WMI.LenovoFanTestData.GetFanMaxSpeedAsync(endpoint.FanId),
        _ => Task.FromResult(-1)
    };

    private Profile GetProfile() => _profile ?? throw new InvalidOperationException("No sensor profile selected");

    private static IEnumerable<FanTableEndpoint> GetRequiredEndpoints(Profile profile)
    {
        yield return profile.Cpu;
        yield return profile.Gpu;

        foreach (var endpoint in profile.Required)
        {
            yield return endpoint;
        }
    }
}
