using System.Collections.Concurrent;

namespace App.Web.Services.Events;

/// <summary>
/// Decides when a person's first request of the day should be recorded as a <see cref="Action"/> event, so
/// "who used this app, and on how many days" can be answered from the central event store.
///
/// Why it exists: on a shared sign-in, one sign-in covers every app on the origin, so the sign-in app's own
/// record cannot say which app a person went on to use, and an app that only records what people change
/// never shows the people who only read.
///
/// One event per person per calendar day (the host's local date), remembered in process memory. A restart
/// forgets, so a person can get a second event that day: count people and days, never rows. The event carries
/// the identity and nothing else: no path, no query, no page, nothing a person typed.
/// </summary>
public sealed class SessionStarts(TimeProvider clock)
{
    /// <summary>The action name every app uses, so one query covers them all.</summary>
    public const string Action = "session-start";

    /// <summary>After a failed write nothing is attempted for this long, so an outage of the event store
    /// costs one slow request, not every request.</summary>
    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(5);

    private const int MaxRemembered = 100_000;

    private readonly ConcurrentDictionary<string, DateOnly> _seen = new(StringComparer.OrdinalIgnoreCase);
    private long _pausedUntilTicks;

    /// <summary>
    /// True exactly once per identity per day: the caller then writes the event, and hands <paramref name="day"/>
    /// back to <see cref="WriteFailed"/> if the write fails.
    /// </summary>
    public bool ShouldRecord(string identity, out DateOnly day)
    {
        var now = clock.GetLocalNow();
        var today = day = DateOnly.FromDateTime(now.DateTime);
        if (now.UtcTicks < Interlocked.Read(ref _pausedUntilTicks)) return false;

        if (_seen.Count >= MaxRemembered) _seen.Clear(); // A bound, not a cache policy: the cost is duplicate events.

        while (true)
        {
            if (_seen.TryGetValue(identity, out var last))
            {
                if (last == today) return false;
                if (_seen.TryUpdate(identity, today, last)) return true;
            }
            else if (_seen.TryAdd(identity, today))
            {
                return true;
            }
        }
    }

    /// <summary>
    /// The write for <paramref name="day"/> failed: forget it, so the person is recorded once the store is back,
    /// and pause. Only that day's mark is removed: a slow write that fails after midnight must not erase the
    /// mark a later request already made, and wrote, for the new day.
    /// </summary>
    public void WriteFailed(string identity, DateOnly day)
    {
        _seen.TryRemove(new KeyValuePair<string, DateOnly>(identity, day));
        Interlocked.Exchange(ref _pausedUntilTicks, (clock.GetLocalNow() + PauseAfterFailure).UtcTicks);
    }
}
