using Fantec.Contracts;

namespace Fantec.Service;

/// <summary>
/// Builds the service's verbose log lines: slow or mutating requests, fan status changes, slow control ticks,
/// and, after a change, how each affected fan follows it until it settles.
/// </summary>
internal sealed class ServiceTrace(Action<string> send)
{
    private static readonly TimeSpan FastRead = TimeSpan.FromMilliseconds(50);
    private const double FollowSeconds = 10;
    private readonly Dictionary<string, Window> windows = [];
    private readonly Dictionary<string, FanStatus> statuses = [];

    private sealed class Window(DateTimeOffset opened, bool named, FanStatus status, double? target)
    {
        public DateTimeOffset Opened { get; } = opened;
        public bool Named { get; set; } = named;
        public FanStatus Status { get; } = status;
        public double? Target { get; } = target;
    }

    public void Request(ClientKind kind, string method, PipeArguments? args, TimeSpan waited, TimeSpan handled,
        string? error, Snapshot before, DateTimeOffset now)
    {
        var read = TraceText.IsRead(method);
        if (read && error is null && waited + handled < FastRead) return;
        var summary = TraceText.Arguments(args);
        send($"{kind} {method}{(summary.Length == 0 ? "" : " " + summary)} waited {waited.TotalMilliseconds:0} ms "
            + $"handled {handled.TotalMilliseconds:0} ms{(error is null ? "" : " " + error)}");
        if (read || error is not null || method is "setWindowHidden" or "renameSlot" or "saveSlot" or "addSlot" or "clearSlot"
            or "dismissDraftNotice" or "exportFile" or "resetMinMax" or "refreshSensors") return;

        // A request that names a fan follows that fan; any other change follows the fans it turns out to move
        // and leaves a window that is already open alone.
        var named = args?.Fan?.Id ?? args?.FanId;
        foreach (var fan in before.Fans)
        {
            if (named is null) windows.TryAdd(fan.Id, new(now, false, fan.Status, fan.Target));
            else if (fan.Id == named) windows[fan.Id] = new(now, true, fan.Status, fan.Target);
        }
    }

    public void Snapshot(Snapshot snapshot)
    {
        foreach (var fan in snapshot.Fans)
        {
            var known = statuses.TryGetValue(fan.Id, out var old);
            statuses[fan.Id] = fan.Status;
            if (!windows.TryGetValue(fan.Id, out var window))
            {
                if (known && old != fan.Status) send($"fan {fan.Id} {old} -> {fan.Status}");
                continue;
            }
            if (!window.Named && fan.Status == window.Status && Near(fan.Target, window.Target, 0.5))
            {
                windows.Remove(fan.Id);       // this change did not move the fan
                continue;
            }
            window.Named = true;
            var elapsed = (snapshot.When - window.Opened).TotalSeconds;
            var settled = fan.Status == FanStatus.Firmware ||
                Near(fan.Duty, fan.Target, 0.5) && (fan.Actual is null || Near(fan.Actual, fan.Duty, 1));
            send($"fan {fan.Id} {fan.Status} target {TraceText.Number(fan.Target)} applied {TraceText.Number(fan.Duty)} "
                + $"actual {TraceText.Number(fan.Actual)} rpm {TraceText.Number(fan.Rpm)} +{elapsed:0.00} s{(settled ? " settled" : "")}");
            if (settled) windows.Remove(fan.Id);
            else if (elapsed >= FollowSeconds)
            {
                send($"fan {fan.Id} not settled after {FollowSeconds:0} s");
                windows.Remove(fan.Id);
            }
        }
    }

    public void Tick(TimeSpan took, int intervalMilliseconds)
    {
        if (took.TotalMilliseconds > 200 || took.TotalMilliseconds > intervalMilliseconds)
            send($"control tick took {took.TotalMilliseconds:0} ms");
    }

    public void Clear()
    {
        windows.Clear();
        statuses.Clear();
    }

    private static bool Near(double? a, double? b, double tolerance) =>
        a is null ? b is null : b is not null && Math.Abs(a.Value - b.Value) < tolerance;
}
