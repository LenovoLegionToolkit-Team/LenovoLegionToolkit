using System.Collections.Generic;
using System.Linq;

namespace LenovoLegionToolkit.Lib.Settings;

public class ITSModeSettings() : AbstractSettings<ITSModeSettings.ITSModeSettingsStore>("itsmode_settings.json")
{
    private static readonly ITSMode[] DefaultOrder = [ITSMode.MmcCool, ITSMode.ItsAuto, ITSMode.MmcPerformance, ITSMode.MmcGeek];

    public IEnumerable<ITSMode> GetOrderedModes(ITSMode[] supportedModes)
    {
        IEnumerable<ITSMode> order = Store.FnQModeOrder is { Count: > 0 } savedOrder ? savedOrder : DefaultOrder;
        return order.Intersect(supportedModes).Union(supportedModes);
    }

    public class ITSModeSettingsStore
    {
        public ITSMode LastState { get; set; } = ITSMode.None;
        public bool RestoreLastStateOnStartup { get; set; } = true;
        public List<ITSMode> FnQModeOrder { get; set; } = [];
        public List<ITSMode> DisabledModes { get; set; } = [];
    }
}
