using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.System.Management;

public static partial class WMI
{
    // ManagementBaseObject (and ManagementObject) wrap a native IWbemClassObject that the GC does not see.
    // It is released by ManagementBaseObject.Dispose(), which *hides* Component.Dispose() ("public new void
    // Dispose()"). A using statement calls IDisposable.Dispose(), i.e. Component.Dispose(), which does NOT release
    // it. So these objects must be disposed by calling Dispose() on a ManagementBaseObject-typed reference, as
    // below. Otherwise each object keeps its native memory until a GC finalizes it, and since the managed side is
    // tiny, GCs are rare: with Win32_ProcessStartTrace (one event per process started on the machine) this grows
    // by ~240 KB per started process, i.e. hundreds of MB to GBs between GCs.

    private static async Task<bool> ExistsAsync(string scope, FormattableString query)
    {
        try
        {
            var queryFormatted = query.ToString(WMIPropertyValueFormatter.Instance);
            var results = await QueryAsync(scope, queryFormatted, _ => true).ConfigureAwait(false);
            return results.Count != 0;
        }
        catch
        {
            return false;
        }
    }

    private static LambdaDisposable Listen(string scope, FormattableString query, Action<PropertyDataCollection> handler)
    {
        var queryFormatted = query.ToString(WMIPropertyValueFormatter.Instance);
        var watcher = new ManagementEventWatcher(scope, queryFormatted);
        watcher.EventArrived += (_, e) =>
        {
            var newEvent = e.NewEvent;
            try
            {
                handler(newEvent.Properties);
            }
            finally
            {
                newEvent.Dispose();
            }
        };
        watcher.Start();

        return new LambdaDisposable(() =>
        {
            watcher.Stop();
            watcher.Dispose();
        });
    }

    private static async Task<IEnumerable<T>> ReadAsync<T>(string scope, FormattableString query, Func<PropertyDataCollection, T> converter)
    {
        try
        {
            var queryFormatted = query.ToString(WMIPropertyValueFormatter.Instance);
            return await QueryAsync(scope, queryFormatted, mo => converter(mo.Properties)).ConfigureAwait(false);
        }
        catch (ManagementException ex)
        {
            throw new ManagementException($"Read failed: {ex.Message} [scope={scope}, query={query}]", ex);
        }
    }

    private static async Task CallAsync(string scope, FormattableString query, string methodName, Dictionary<string, object> methodParams, bool throwOnFailure = true)
    {
        try
        {
            var queryFormatted = query.ToString(WMIPropertyValueFormatter.Instance);
            await InvokeFirstAsync<object?>(scope, queryFormatted, methodName, methodParams, null).ConfigureAwait(false);
        }
        catch (ManagementException ex)
        {
            var methodParamsStr = string.Join(", ", methodParams.Select(kv => $"{kv.Key}={kv.Value}"));
            var message = $"Call failed: {ex.Message}. [scope={scope}, query={query}, methodName={methodName}, methodParams={{{methodParamsStr}}}]";

            if (throwOnFailure)
            {
                throw new ManagementException(message, ex);
            }

            Log.Instance.Trace($"{message}");
        }
    }

    private static async Task<T> CallAsync<T>(string scope, FormattableString query, string methodName, Dictionary<string, object> methodParams, Func<PropertyDataCollection, T> converter, bool throwOnFailure = true)
    {
        try
        {
            var queryFormatted = query.ToString(WMIPropertyValueFormatter.Instance);
            return await InvokeFirstAsync(scope, queryFormatted, methodName, methodParams, converter).ConfigureAwait(false);
        }
        catch (ManagementException ex)
        {
            var methodParamsStr = string.Join(", ", methodParams.Select(kv => $"{kv.Key}={kv.Value}"));
            var message = $"Call failed: {ex.Message}. [scope={scope}, query={query}, methodName={methodName}, methodParams={{{methodParamsStr}}}]";

            if (throwOnFailure)
            {
                throw new ManagementException(message, ex);
            }

            Log.Instance.Trace($"{message}");

            return default!;
        }
    }

    private static Task<List<T>> QueryAsync<T>(string scope, string query, Func<ManagementBaseObject, T> selector) => Task.Run(() =>
    {
        using var mos = new ManagementObjectSearcher(scope, query);
        using var managementObjects = mos.Get();

        var result = new List<T>();
        foreach (var managementObject in managementObjects)
        {
            try
            {
                result.Add(selector(managementObject));
            }
            finally
            {
                managementObject.Dispose();
            }
        }

        return result;
    });

    private static Task<T> InvokeFirstAsync<T>(string scope, string query, string methodName, Dictionary<string, object> methodParams, Func<PropertyDataCollection, T>? converter) => Task.Run(() =>
    {
        using var mos = new ManagementObjectSearcher(scope, query);
        using var managementObjects = mos.Get();

        // Like the previous FirstOrDefault(): take the first result and stop enumerating, so no further
        // provider call can fail after the target is selected (which would skip its disposal below).
        ManagementObject? target = null;
        foreach (var managementObject in managementObjects)
        {
            if (managementObject is ManagementObject mo)
            {
                target = mo;
                break;
            }

            managementObject.Dispose();
        }

        if (target is null)
            throw new InvalidOperationException("No results in query");

        ManagementBaseObject? methodParamsObject = null;
        ManagementBaseObject? resultObject = null;
        try
        {
            methodParamsObject = target.GetMethodParameters(methodName);
            foreach (var pair in methodParams)
                methodParamsObject[pair.Key] = pair.Value;

            resultObject = target.InvokeMethod(methodName, methodParamsObject, new InvokeMethodOptions());
            return converter is null ? default! : converter(resultObject.Properties);
        }
        finally
        {
            resultObject?.Dispose();
            methodParamsObject?.Dispose();
            target.Dispose();
        }
    });

    private class WMIPropertyValueFormatter : IFormatProvider, ICustomFormatter
    {
        public static readonly WMIPropertyValueFormatter Instance = new();

        private WMIPropertyValueFormatter() { }

        public object GetFormat(Type? formatType)
        {
            if (formatType == typeof(ICustomFormatter))
                return this;

            throw new InvalidOperationException("Invalid type of formatted");
        }

        public string Format(string? format, object? arg, IFormatProvider? formatProvider)
        {
            var stringArg = arg?.ToString()?.Replace("\\", "\\\\");
            return stringArg ?? string.Empty;
        }
    }
}
