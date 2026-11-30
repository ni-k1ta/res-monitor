using System.Diagnostics;
using System.Management;

namespace ResMonitor.Monitoring;

/// <summary>
/// Reads VM state and guest heartbeat straight from Hyper-V (WMI root\virtualization\v2).
/// No networking involved, so VPNs have no influence. One query serves all VM tiles.
/// Requires membership in the local "Hyper-V Administrators" group (or running elevated).
/// </summary>
public static class HyperV
{
    public sealed record Vm(string Id, string Name, ushort State, ulong OnTimeMs, ushort Heartbeat);

    private static readonly object Gate = new();
    private static Dictionary<string, Vm> _vms = new(StringComparer.OrdinalIgnoreCase);
    private static string? _error;
    private static long _at;
    private static ManagementScope? _scope;

    public const string AccessDenied = "access denied";

    public static (Vm? Vm, string? Error) Find(string nameOrId)
    {
        lock (Gate)
        {
            if (_at == 0 || Stopwatch.GetElapsedTime(_at).TotalMilliseconds > 1500)
                Refresh();

            if (_error is not null) return (null, _error);
            return (_vms.TryGetValue(nameOrId.Trim(), out var vm) ? vm : null, null);
        }
    }

    /// <summary>Distinct VM names Hyper-V returned on the last query (for "not found" hints).</summary>
    public static IReadOnlyList<string> KnownNames()
    {
        lock (Gate)
            return _vms.Values.Select(v => v.Name).Distinct().OrderBy(n => n).ToList();
    }

    private static string _lastLogged = "";

    private static void Refresh()
    {
        _at = Stopwatch.GetTimestamp();
        try
        {
            if (_scope is null)
            {
                _scope = new ManagementScope(@"\\.\root\virtualization\v2");
                _scope.Connect();
            }

            var heartbeats = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
            using (var searcher = new ManagementObjectSearcher(_scope,
                       new ObjectQuery("SELECT SystemName, OperationalStatus FROM Msvm_HeartbeatComponent")))
            using (var results = searcher.Get())
            {
                foreach (var item in results)
                {
                    using var mo = (ManagementObject)item;
                    if (mo["SystemName"] is string system && mo["OperationalStatus"] is ushort[] { Length: > 0 } status)
                        heartbeats[system] = status[0];
                }
            }

            var vms = new Dictionary<string, Vm>(StringComparer.OrdinalIgnoreCase);
            using (var searcher = new ManagementObjectSearcher(_scope,
                       new ObjectQuery("SELECT Name, ElementName, EnabledState, OnTimeInMilliseconds FROM Msvm_ComputerSystem")))
            using (var results = searcher.Get())
            {
                foreach (var item in results)
                {
                    using var mo = (ManagementObject)item;
                    var id = mo["Name"] as string;
                    if (id is null || !Guid.TryParse(id, out _)) continue; // the host itself

                    var name = mo["ElementName"] as string ?? id;
                    var state = mo["EnabledState"] is null ? (ushort)0 : Convert.ToUInt16(mo["EnabledState"]);
                    var onTime = mo["OnTimeInMilliseconds"] is null ? 0UL : Convert.ToUInt64(mo["OnTimeInMilliseconds"]);
                    heartbeats.TryGetValue(id, out var heartbeat);

                    var vm = new Vm(id, name, state, onTime, heartbeat);
                    vms[name] = vm;
                    vms.TryAdd(id, vm);
                }
            }

            _vms = vms;
            _error = null;

            var summary = string.Join(", ", vms.Values.Select(v => v.Name).Distinct());
            if (summary != _lastLogged)
            {
                _lastLogged = summary;
                Services.Log.Write($"Hyper-V: {vms.Values.Distinct().Count()} VM(s) visible: [{summary}]");
            }
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AccessDenied)
        {
            Fail(AccessDenied);
        }
        catch (UnauthorizedAccessException)
        {
            Fail(AccessDenied);
        }
        catch (ManagementException ex) when (ex.ErrorCode is ManagementStatus.InvalidNamespace or ManagementStatus.InvalidClass)
        {
            Fail("Hyper-V not installed");
        }
        catch (Exception ex)
        {
            Fail(ex.Message);
        }
    }

    private static void Fail(string error)
    {
        _error = error;
        _scope = null;
    }

    public static string StateName(ushort state) => state switch
    {
        2 => "Running",
        3 => "Off",
        4 => "Stopping",
        6 or 32769 => "Saved",
        9 or 32768 => "Paused",
        10 or 32770 => "Starting",
        11 => "Reset",
        32771 => "Snapshot",
        32773 => "Saving",
        32774 => "Stopping",
        32776 => "Pausing",
        32777 => "Resuming",
        _ => "Unknown"
    };
}
