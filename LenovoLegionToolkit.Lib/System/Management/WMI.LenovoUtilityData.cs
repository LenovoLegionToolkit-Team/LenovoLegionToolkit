using System;
using System.Threading.Tasks;

// ReSharper disable InconsistentNaming
// ReSharper disable StringLiteralTypo

namespace LenovoLegionToolkit.Lib.System.Management;

public static partial class WMI
{
    public static class LenovoUtilityData
    {
        public static Task<bool> ExistsAsync() => WMI.ExistsAsync("root\\WMI", $"SELECT * FROM LENOVO_UTILITY_DATA");

        public static async Task SetFeatureAsync(SpecialKeyLedState ledState)
        {
            var result = await CallAsync("root\\WMI",
                $"SELECT * FROM LENOVO_UTILITY_DATA",
                "SetFeature",
                new() { { "featuretype", (uint)ledState } },
                props => (uint)props["Data"].Value).ConfigureAwait(false);

            if (result != 0)
                throw new InvalidOperationException($"LENOVO_UTILITY_DATA.SetFeature returned {result}.");
        }

        public static async Task<bool> GetFeatureSupportStateAsync(int dataType, uint minVersion)
        {
            var data = await CallAsync<uint>("root\\WMI", $"SELECT * FROM LENOVO_UTILITY_DATA", "GetIfSupportOrVersion", new() { { "datatype", dataType } }, props => (uint)props["Data"].Value);
            return data >= minVersion;
        }
    }
}
