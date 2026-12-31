using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Threading.Tasks;

// ReSharper disable InconsistentNaming
// ReSharper disable StringLiteralTypo

namespace LenovoLegionToolkit.Lib.System.Management;

public static partial class WMI
{
    public static class LenovoReportDirectBiosData
    {
        public static Task<bool> ExistsAsync() => WMI.ExistsAsync("root\\WMI", $"SELECT * FROM LENOVO_REPORT_DIRECT_BIOS_DATA");

        public static Task<IEnumerable<DirectBiosSetting>> ReadAsync() => WMI.ReadAsync("root\\WMI",
            $"SELECT * FROM LENOVO_REPORT_DIRECT_BIOS_DATA",
            pdc =>
            {
                var optionNum = Convert.ToInt32(pdc["Option_num"].Value);
                var names = (string[]?)pdc["Option_name"].Value ?? [];
                var helps = (string[]?)pdc["Option_help"].Value ?? [];
                var values = ((Array?)pdc["Option_value"].Value)?.Cast<object>().Select(v => Convert.ToInt32(v)).ToArray() ?? [];
                var count = Math.Min(optionNum, Math.Min(names.Length, Math.Min(helps.Length, values.Length)));
                var options = Enumerable.Range(0, count)
                    .Select(i => new DirectBiosOption(names[i] ?? string.Empty, helps[i] ?? string.Empty, values[i]))
                    .ToArray();

                var biosCategory = TryGetPropertyValue(pdc, "BIOSCategory") is { } cat ? Convert.ToString(cat) : null;
                var biosCategoryValue = TryGetPropertyValue(pdc, "BIOSCategoryValue") is { } catVal ? Convert.ToInt32(catVal) : (int?)null;

                return new DirectBiosSetting(
                    Convert.ToInt32(pdc["Setup_ID"].Value),
                    Convert.ToString(pdc["Name"].Value) ?? string.Empty,
                    Convert.ToString(pdc["Help"].Value) ?? string.Empty,
                    Convert.ToInt32(pdc["LanguageID"].Value),
                    Convert.ToInt32(pdc["RebootFlag"].Value),
                    (DirectBiosDiscreteData)Convert.ToInt32(pdc["DiscreteData"].Value),
                    Convert.ToInt32(pdc["default_num"].Value),
                    Convert.ToInt32(pdc["Min_Value"].Value),
                    Convert.ToInt32(pdc["Max_Value"].Value),
                    Convert.ToInt32(pdc["Step"].Value),
                    Convert.ToInt32(pdc["DependOnID"].Value),
                    Convert.ToInt32(pdc["DependOnValue"].Value),
                    options,
                    biosCategory,
                    biosCategoryValue);
            });

        private static object? TryGetPropertyValue(PropertyDataCollection pdc, string name)
        {
            foreach (PropertyData property in pdc)
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value;
                }
            }

            return null;
        }
    }
}
