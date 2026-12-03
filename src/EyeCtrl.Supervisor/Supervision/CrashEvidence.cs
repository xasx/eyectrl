namespace EyeCtrl.Supervisor.Supervision;

using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using Serilog;

/// <summary>
/// D8: did Windows record a crash of one of these App processes? Reads the Application log's
/// "Application Error" event 1000, which Windows Error Reporting writes as it starts on a crashed
/// process (under 1 s after each 01.12 crash; the first dump file appeared up to 50 s later). The
/// fields are positional, so the answer does not depend on the Windows language. A hung process has
/// no such record.
/// </summary>
internal sealed class CrashEvidence
{
    /// <summary>How far back a record counts: longer than any detection delay (hang threshold,
    /// startup grace, backoff).</summary>
    internal static readonly TimeSpan Lookback = TimeSpan.FromMinutes(5);

    private const int AppNameField = 0;
    private const int ProcessIdField = 8;

    private readonly string _appExeName;
    private readonly Func<IEnumerable<IReadOnlyList<object?>>> _readRecords;

    public CrashEvidence(string appExePath, Func<IEnumerable<IReadOnlyList<object?>>>? readRecords = null)
    {
        _appExeName = Path.GetFileName(appExePath);
        _readRecords = readRecords ?? ReadRecentApplicationErrors;
    }

    /// <summary>True when a recent record names the App exe and one of <paramref name="pids"/>. Never
    /// throws: an unreadable log means no evidence, which keeps the pre-D8 behaviour.</summary>
    public bool HasCrashRecord(params int?[] pids)
    {
        if (pids.All(pid => pid is null)) return false;
        try
        {
            foreach (var fields in _readRecords())
            {
                if (fields.Count > ProcessIdField
                    && fields[AppNameField] is string app
                    && string.Equals(app, _appExeName, StringComparison.OrdinalIgnoreCase)
                    && ToPid(fields[ProcessIdField]) is { } crashed
                    && pids.Contains(crashed))
                    return true;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not read the Application log for a crash record; assuming there is none.");
        }
        return false;
    }

    /// <summary>
    /// Did the instance a relaunch replaces crash? Names that one instance only: the bound process,
    /// or the last verified heartbeat's pid when none is bound (a failed Adopt). Asking about both
    /// would let an earlier instance's record start a wait for a successor that merely hangs.
    /// </summary>
    public bool ReplacedInstanceCrashed(int? boundPid, int? lastHeartbeatPid) =>
        HasCrashRecord(boundPid ?? lastHeartbeatPid);

    /// <summary>The pid field is an integer on current Windows; older layouts write it as hex text.</summary>
    private static int? ToPid(object? value) => value switch
    {
        int pid => pid,
        uint pid => unchecked((int)pid),
        string text when text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) => hex,
        _ => null,
    };

    /// <summary>The production query: Windows' crash records, no older than <see cref="Lookback"/>.</summary>
    internal static string ApplicationErrorQuery =>
        "*[System[Provider[@Name='Application Error'] and (EventID=1000) and "
        + $"TimeCreated[timediff(@SystemTime) <= {(long)Lookback.TotalMilliseconds}]]]";

    /// <summary>The production reader: field values of the recent event-1000 records, newest first.</summary>
    internal static IEnumerable<IReadOnlyList<object?>> ReadRecentApplicationErrors()
    {
        var query = new EventLogQuery("Application", PathType.LogName, ApplicationErrorQuery)
        {
            ReverseDirection = true,
        };
        using var reader = new EventLogReader(query);
        while (reader.ReadEvent() is { } record)
        {
            using (record)
                yield return record.Properties.Select(property => (object?)property.Value).ToArray();
        }
    }
}
