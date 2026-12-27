using System.Globalization;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using LatencyForge.Core.Clock;
using LatencyForge.Core.Models;

namespace LatencyForge.Collector.Telemetry;

/// <summary>
/// Watches Windows System Event Log for latency/stability incidents (Netwtw10 6062, BTHUSB 17,
/// WHEA-Logger, nvlddmkm, stornvme, UserModePowerService 12) using native wevtapi.dll subscriptions
/// and maps timestamps into the QPC domain via UtcQpcCalibrator.
/// </summary>
public sealed partial class EventLogWatcher : IDisposable
{
    private const int MaxStoredIncidents = 256;
    private const uint EvtSubscribeToFutureEvents = 1;
    private const uint EvtRenderEventXml = 1;
    private const uint EvtSubscribeActionDeliver = 1;

    private const string SystemChannelName = "System";
    private const string XPathQuery =
        "*[System[" +
        "(Provider[@Name='Netwtw10' or @Name='Netwtw12' or @Name='Netwtw14'] and EventID=6062) or " +
        "(Provider[@Name='BTHUSB'] and EventID=17) or " +
        "(Provider[@Name='Microsoft-Windows-WHEA-Logger']) or " +
        "(Provider[@Name='nvlddmkm']) or " +
        "(Provider[@Name='stornvme']) or " +
        "(Provider[@Name='Display'] and EventID=4101) or " +
        "(Provider[@Name='Microsoft-Windows-UserModePowerService'] and EventID=12)" +
        "]]";

    private readonly UtcQpcCalibrator _calibrator;
    private readonly object _sync = new();
    private readonly Queue<EventLogIncident> _incidents = new(MaxStoredIncidents);

    private nint _subscriptionHandle;
    private EvtSubscribeCallbackDelegate? _callbackPin;
    private bool _disposed;

    public bool IsActive { get; private set; }
    public string? LastError { get; private set; }

    public event Action<EventLogIncident>? IncidentRecorded;

    public EventLogWatcher(UtcQpcCalibrator calibrator)
    {
        _calibrator = calibrator ?? throw new ArgumentNullException(nameof(calibrator));
    }

    public bool TryStart()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (IsActive && _subscriptionHandle != 0) return true;

            try
            {
                _callbackPin = OnEventReceived;
                nint handle = EvtSubscribe(
                    session: 0,
                    signalEvent: 0,
                    channelPath: SystemChannelName,
                    query: XPathQuery,
                    bookmark: 0,
                    context: 0,
                    callback: _callbackPin,
                    flags: EvtSubscribeToFutureEvents);

                if (handle == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    LastError = $"EvtSubscribe failed with Win32 error {err}.";
                    IsActive = false;
                    return false;
                }

                _subscriptionHandle = handle;
                IsActive = true;
                LastError = null;
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                IsActive = false;
                return false;
            }
        }
    }

    public IReadOnlyList<EventLogIncident> GetRecentIncidents(int maxCount = 64)
    {
        lock (_sync)
        {
            if (_incidents.Count == 0) return [];
            EventLogIncident[] arr = _incidents.ToArray();
            if (arr.Length <= maxCount) return arr;

            var slice = new EventLogIncident[maxCount];
            Array.Copy(arr, arr.Length - maxCount, slice, 0, maxCount);
            return slice;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _incidents.Clear();
        }
    }

    private uint OnEventReceived(uint action, nint context, nint eventHandle)
    {
        if (action != EvtSubscribeActionDeliver || eventHandle == 0)
        {
            return 0;
        }

        try
        {
            string? xml = RenderEventXml(eventHandle);
            if (string.IsNullOrWhiteSpace(xml))
            {
                return 0;
            }

            EventLogIncident? incident = ParseIncident(xml);
            if (incident != null)
            {
                lock (_sync)
                {
                    if (_incidents.Count >= MaxStoredIncidents)
                    {
                        _incidents.Dequeue();
                    }
                    _incidents.Enqueue(incident);
                }

                IncidentRecorded?.Invoke(incident);
            }
        }
        catch
        {
            // Never throw across native callback boundary.
        }

        return 0;
    }

    private unsafe string? RenderEventXml(nint eventHandle)
    {
        uint bufferSize = 8192;
        byte[] buffer = new byte[bufferSize];

        fixed (byte* pBuf = buffer)
        {
            if (EvtRender(0, eventHandle, EvtRenderEventXml, bufferSize, pBuf, out uint used, out _))
            {
                return Marshal.PtrToStringUni((nint)pBuf, (int)(used / 2)).TrimEnd('\0');
            }

            const int ErrorInsufficientBuffer = 122;
            if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || used == 0 || used > 256 * 1024)
            {
                return null;
            }

            buffer = new byte[used];
            fixed (byte* pBuf2 = buffer)
            {
                if (EvtRender(0, eventHandle, EvtRenderEventXml, used, pBuf2, out uint used2, out _))
                {
                    return Marshal.PtrToStringUni((nint)pBuf2, (int)(used2 / 2)).TrimEnd('\0');
                }
            }
        }

        return null;
    }

    private EventLogIncident? ParseIncident(string xml)
    {
        XDocument doc = XDocument.Parse(xml);
        XElement? root = doc.Root;
        if (root == null) return null;

        XNamespace ns = root.Name.Namespace;
        XElement? sys = root.Element(ns + "System");
        if (sys == null) return null;

        string provider = sys.Element(ns + "Provider")?.Attribute("Name")?.Value ?? "Unknown";
        int eventId = int.TryParse(sys.Element(ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
            ? id
            : 0;
        int levelNum = int.TryParse(sys.Element(ns + "Level")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl)
            ? lvl
            : 4;
        string level = levelNum switch
        {
            1 => "Critical",
            2 => "Error",
            3 => "Warning",
            4 => "Information",
            _ => "Verbose"
        };

        string? timeStr = sys.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value;
        DateTimeOffset utc = DateTimeOffset.TryParse(
            timeStr,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset parsed)
            ? parsed
            : DateTimeOffset.UtcNow;

        long qpc = _calibrator.UtcToQpc(utc);

        XElement? eventData = root.Element(ns + "EventData");
        string details = eventData != null
            ? string.Join("; ", eventData.Elements().Select(static e =>
                string.IsNullOrEmpty(e.Attribute("Name")?.Value)
                    ? e.Value
                    : $"{e.Attribute("Name")!.Value}={e.Value}").Where(static s => !string.IsNullOrWhiteSpace(s)).Take(6))
            : string.Empty;

        string message = string.IsNullOrWhiteSpace(details)
            ? $"{provider} EventID {eventId} ({level})"
            : $"{provider} EventID {eventId}: {details}";

        return new EventLogIncident(
            TimestampUtc: utc,
            TimestampQpc: qpc,
            LogName: SystemChannelName,
            ProviderName: provider,
            EventId: eventId,
            Level: level,
            Message: message);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            if (_subscriptionHandle != 0)
            {
                EvtClose(_subscriptionHandle);
                _subscriptionHandle = 0;
            }

            _callbackPin = null;
            IsActive = false;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint EvtSubscribeCallbackDelegate(uint action, nint userContext, nint eventHandle);

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint EvtSubscribe(
        nint session,
        nint signalEvent,
        string channelPath,
        string query,
        nint bookmark,
        nint context,
        EvtSubscribeCallbackDelegate callback,
        uint flags);

    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EvtRender(
        nint context,
        nint fragment,
        uint flags,
        uint bufferSize,
        byte* buffer,
        out uint bufferUsed,
        out uint propertyCount);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EvtClose(nint handle);
}
