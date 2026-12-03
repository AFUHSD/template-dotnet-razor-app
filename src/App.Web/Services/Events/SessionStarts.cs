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
///
/// When a write fails, nothing is attempted for <see cref="PauseAfterFailure"/>. People who arrive during the
/// pause are not dropped: they are held, and written a few at a time after later writes that succeed
/// (<see cref="TakeDeferred"/>). What is still held at midnight, or when the process stops, is lost.
/// </summary>
public sealed class SessionStarts(TimeProvider clock)
{
    /// <summary>The action name every app uses, so one query covers them all.</summary>
    public const string Action = "session-start";

    /// <summary>After a failed write nothing is attempted for this long, so an outage of the event store
    /// costs one slow request, not every request.</summary>
    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromMinutes(5);

    private const int MaxRemembered = 100_000;
    private const int MaxDeferred = 5_000;

    /// <summary>How many held people one request may be asked to write.</summary>
    public const int MaxPerTake = 20;

    private readonly ConcurrentDictionary<string, DateOnly> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateOnly> _deferred = new(StringComparer.OrdinalIgnoreCase);
    private long _pausedUntilTicks;

    /// <summary>
    /// True exactly once per identity per day: the caller then writes the event, and hands <paramref name="day"/>
    /// back to <see cref="WriteFailed"/> if the write fails. During a pause it is false, and the person is held.
    /// </summary>
    public bool ShouldRecord(string identity, out DateOnly day)
    {
        var now = clock.GetLocalNow();
        var today = day = DateOnly.FromDateTime(now.DateTime);
        if (now.UtcTicks < Interlocked.Read(ref _pausedUntilTicks))
        {
            if (!(_seen.TryGetValue(identity, out var seen) && seen == today)) Hold(identity, today);
            return false;
        }

        if (_seen.Count >= MaxRemembered) _seen.Clear(); // A bound, not a cache policy: the cost is duplicate events.

        if (!Claim(identity, today)) return false;

        _deferred.TryRemove(identity, out _); // The caller is about to write this person: no second, held copy.
        return true;
    }

    /// <summary>
    /// Marks the identity as recorded for <paramref name="day"/> unless it already is, for that day or a later
    /// one. One compare-and-set, so of two callers racing for the same person exactly one wins.
    /// </summary>
    private bool Claim(string identity, DateOnly day)
    {
        while (true)
        {
            if (_seen.TryGetValue(identity, out var last))
            {
                if (last >= day) return false;
                if (_seen.TryUpdate(identity, day, last)) return true;
            }
            else if (_seen.TryAdd(identity, day))
            {
                return true;
            }
        }
    }

    /// <summary>
    /// The write succeeded. A store that stamps the time itself dates the event when the write finishes, so a
    /// write that began just before midnight and finished after it is on the new day: that day is marked too,
    /// or the person's next request would add a second event with the same date.
    /// </summary>
    public void Written(string identity) => Claim(identity, DateOnly.FromDateTime(clock.GetLocalNow().DateTime));

    /// <summary>
    /// The write for <paramref name="day"/> failed: hold the person, so they are recorded once the store is
    /// back, and pause. Only that day's mark is removed: a slow write that fails after midnight must not erase
    /// the mark a later request already made, and wrote, for the new day.
    /// </summary>
    public void WriteFailed(string identity, DateOnly day)
    {
        if (_seen.TryRemove(new KeyValuePair<string, DateOnly>(identity, day))) Hold(identity, day);
        Interlocked.Exchange(ref _pausedUntilTicks, (clock.GetLocalNow() + PauseAfterFailure).UtcTicks);
    }

    /// <summary>
    /// The write for <paramref name="day"/> was abandoned (the request was cancelled), with nothing wrong at the
    /// store: hold the person without pausing anybody.
    /// </summary>
    public void NotWritten(string identity, DateOnly day)
    {
        if (_seen.TryRemove(new KeyValuePair<string, DateOnly>(identity, day))) Hold(identity, day);
    }

    /// <summary>
    /// After a write has succeeded: some of the people held during a pause, each now marked as recorded. The
    /// caller writes one event for each, and gives back any it could not write with <see cref="WriteFailed"/>.
    ///
    /// At most <see cref="MaxPerTake"/> at a time, so the request that happens to follow an outage is not the
    /// one that pays for all of it; the rest go out with later first-of-day writes. Only people held TODAY: the
    /// event has no field for when it happened, so one written after midnight would count on the wrong day.
    /// Yesterday's are dropped, which is the one case where a visit goes unrecorded.
    /// </summary>
    public IReadOnlyList<(string Identity, DateOnly Day)> TakeDeferred()
    {
        if (_deferred.IsEmpty) return [];

        var today = DateOnly.FromDateTime(clock.GetLocalNow().DateTime);
        var taken = new List<(string, DateOnly)>();
        foreach (var held in _deferred)
        {
            if (taken.Count >= MaxPerTake) break;
            if (!_deferred.TryRemove(held)) continue;
            if (held.Value != today) continue;
            // False when they came back after the pause and were recorded in the ordinary way.
            if (Claim(held.Key, held.Value)) taken.Add((held.Key, held.Value));
        }
        return taken;
    }

    private void Hold(string identity, DateOnly day)
    {
        // A bound: beyond it the newest arrivals of a long outage are not held, and are recorded on their next visit.
        // Someone already held keeps the LATER of the two days: held from before midnight and back again after it,
        // it is today's visit that can still be written.
        if (_deferred.ContainsKey(identity) || _deferred.Count < MaxDeferred)
            _deferred.AddOrUpdate(identity, day, (_, held) => day > held ? day : held);
    }
}
