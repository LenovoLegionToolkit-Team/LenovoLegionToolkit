using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Features;

public class DirectBiosFeature
{
    private const int DefaultLanguageId = 1;

    public async Task<bool> IsSupportedAsync()
    {
        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        return mi.Properties.SupportBiosSettings;
    }

    public async Task<IReadOnlyList<DirectBiosSettingItem>> GetSettingsAsync()
    {
        if (!await IsSupportedAsync().ConfigureAwait(false))
        {
            return [];
        }

        var raw = await WMI.LenovoReportDirectBiosData.ReadAsync().ConfigureAwait(false);
        var items = new List<DirectBiosSettingItem>();

        foreach (var setting in FilterSettings(raw))
        {
            var value = await TryGetValueAsync(setting.SetupId).ConfigureAwait(false);
            items.Add(new DirectBiosSettingItem(setting, value));
        }

        return items;
    }

    public async Task<DirectBiosApplyResult> ApplySettingsAsync(IReadOnlyDictionary<int, int> changes)
    {
        var errors = new Dictionary<int, string>();

        foreach (var (setupId, value) in changes)
        {
            try
            {
                await SetValueAsync(setupId, value).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Failed to apply DirectBIOS setting. [setupId=0x{setupId:X8}, value={value}]", ex);
                errors[setupId] = ex.Message;
            }
        }

        return new DirectBiosApplyResult(changes.Count - errors.Count, errors);
    }

    private static IEnumerable<DirectBiosSetting> FilterSettings(IEnumerable<DirectBiosSetting> raw) =>
        raw.Where(s => s.SetupId != 0)
           .GroupBy(s => s.SetupId)
           .Select(g => g.FirstOrDefault(s => s.LanguageId == DefaultLanguageId) is { SetupId: not 0 } match ? match : g.First());

    private static async Task<int?> TryGetValueAsync(int setupId)
    {
        try
        {
            return await WMI.LenovoOtherMethod.GetFeatureValueAsync(unchecked((uint)setupId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to read DirectBIOS value. [setupId=0x{setupId:X8}]", ex);
            return null;
        }
    }

    private static Task SetValueAsync(int setupId, int value)
    {
        Log.Instance.Trace($"Setting DirectBIOS value. [setupId=0x{setupId:X8}, value={value}]");
        return WMI.LenovoOtherMethod.SetFeatureValueAsync(unchecked((uint)setupId), value);
    }
}
