using System.Net;
using App.Web.Services.Access;
using App.Web.Services.Events;
using Microsoft.Extensions.DependencyInjection;

namespace App.Web.Tests;

/// <summary>
/// Usage: a permitted person's first request of the day writes one "session-start" event, through the whole
/// pipeline. Not one per request, none for a person who is refused, and never at the cost of the page.
/// </summary>
public sealed class SessionStartTests
{
    private const string Home = "/my-app/";

    private static AppFactory Hosted(IEventLog events, TimeProvider? clock = null) =>
        new AppFactory().With("PathBase", "my-app").WithServices(services =>
        {
            services.AddSingleton(events);
            if (clock is not null) services.AddSingleton(clock);
        });

    private static List<AppEvent> Starts(RecordingEventLog events) =>
        events.Written.Where(e => e.Action == SessionStarts.Action).ToList();

    [Fact]
    public async Task The_first_request_of_the_day_writes_one_event_and_later_requests_write_none()
    {
        var events = new RecordingEventLog();
        using var factory = Hosted(events);
        using var client = factory.CreateClient();

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri(Home, UriKind.Relative))).StatusCode);
        await client.GetAsync(new Uri("/my-app/staff/help", UriKind.Relative));

        var start = Assert.Single(Starts(events));
        Assert.Equal("Success", start.Status);
        Assert.Equal("developer@example.org", start.Identity);
        // The identity and nothing else: no path, no query, nothing a person typed.
        Assert.Null(start.Detail);
    }

    [Fact]
    public async Task A_new_day_writes_a_new_event()
    {
        var events = new RecordingEventLog();
        var clock = new FakeTime();
        using var factory = Hosted(events, clock);
        using var client = factory.CreateClient();

        await client.GetAsync(new Uri(Home, UriKind.Relative));
        clock.Advance(TimeSpan.FromHours(15)); // 23:00 the same day
        await client.GetAsync(new Uri(Home, UriKind.Relative));
        Assert.Single(Starts(events));

        clock.Advance(TimeSpan.FromHours(2)); // 01:00 the next day
        await client.GetAsync(new Uri(Home, UriKind.Relative));
        Assert.Equal(2, Starts(events).Count);
    }

    [Fact]
    public async Task A_person_who_is_refused_gets_no_session_start()
    {
        var events = new RecordingEventLog();
        using var factory = Hosted(events).With("Access:AllowedEmailDomain", "elsewhere.example");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        await client.GetAsync(new Uri(Home, UriKind.Relative));

        Assert.Empty(Starts(events));
        Assert.Contains(events.Written, e => e.Action == "access-denied");
    }

    [Fact]
    public async Task A_store_that_is_down_does_not_fail_the_page_and_is_not_asked_on_every_request()
    {
        var events = new RecordingEventLog { Failing = true };
        var clock = new FakeTime();
        using var factory = Hosted(events, clock);
        using var client = factory.CreateClient();

        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri(Home, UriKind.Relative))).StatusCode);
        Assert.Equal(1, events.Attempts);

        // Once the store is back and the pause has passed, the person is recorded after all.
        events.Failing = false;
        clock.Advance(SessionStarts.PauseAfterFailure + TimeSpan.FromSeconds(1));
        await client.GetAsync(new Uri(Home, UriKind.Relative));
        Assert.Single(Starts(events));
    }

    [Fact]
    public void Each_identity_is_recorded_once_a_day_whatever_the_case_of_the_address()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        Assert.True(sessions.ShouldRecord("person@example.org", out _));
        Assert.False(sessions.ShouldRecord("PERSON@example.org", out _));
        Assert.True(sessions.ShouldRecord("other@example.org", out _));

        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(sessions.ShouldRecord("person@example.org", out _));
        Assert.False(sessions.ShouldRecord("person@example.org", out _));
    }

    [Fact]
    public void A_write_that_fails_after_midnight_does_not_erase_the_new_days_mark()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        // Yesterday's write is still in flight when the person comes back the next day and is recorded.
        Assert.True(sessions.ShouldRecord("person@example.org", out var yesterday));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(sessions.ShouldRecord("person@example.org", out _));

        // Now yesterday's write fails. Today's mark stands: no second event today, even after the pause.
        sessions.WriteFailed("person@example.org", yesterday);
        clock.Advance(SessionStarts.PauseAfterFailure + TimeSpan.FromSeconds(1));
        Assert.False(sessions.ShouldRecord("person@example.org", out _));
    }

    [Fact]
    public void People_who_come_only_during_the_pause_are_held_and_written_after_the_next_success()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        // The store fails on the first person. Two more people come while nothing is being attempted.
        Assert.True(sessions.ShouldRecord("first@example.org", out var day));
        sessions.WriteFailed("first@example.org", day);
        Assert.False(sessions.ShouldRecord("second@example.org", out _));
        Assert.False(sessions.ShouldRecord("third@example.org", out _));
        Assert.False(sessions.ShouldRecord("third@example.org", out _));

        // The pause ends. The third person comes back and is written in the ordinary way; after that write
        // succeeds, the two who never came back are handed over, once.
        clock.Advance(SessionStarts.PauseAfterFailure + TimeSpan.FromSeconds(1));
        Assert.True(sessions.ShouldRecord("third@example.org", out _));
        var held = sessions.TakeDeferred().Select(h => h.Identity).Order().ToList();
        Assert.Equal(["first@example.org", "second@example.org"], held);
        Assert.Empty(sessions.TakeDeferred());

        // Everyone is now recorded for the day.
        Assert.False(sessions.ShouldRecord("first@example.org", out _));
        Assert.False(sessions.ShouldRecord("second@example.org", out _));
        Assert.False(sessions.ShouldRecord("third@example.org", out _));
    }

    [Fact]
    public void Held_people_go_out_a_few_at_a_time_and_never_on_a_later_day()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        // An outage: one failure, then thirty people during the pause.
        Assert.True(sessions.ShouldRecord("first@example.org", out var day));
        sessions.WriteFailed("first@example.org", day);
        for (var i = 0; i < 30; i++) Assert.False(sessions.ShouldRecord($"p{i}@example.org", out _));

        // One request is never asked to write the whole backlog.
        clock.Advance(SessionStarts.PauseAfterFailure + TimeSpan.FromSeconds(1));
        var firstBatch = sessions.TakeDeferred();
        var secondBatch = sessions.TakeDeferred();
        Assert.Equal(SessionStarts.MaxPerTake, firstBatch.Count);
        Assert.Equal(31 - SessionStarts.MaxPerTake, secondBatch.Count);
        Assert.Empty(firstBatch.Select(h => h.Identity).Intersect(secondBatch.Select(h => h.Identity)));

        // Held past midnight: the event cannot say when it happened, so it is dropped, not written on the wrong day.
        Assert.True(sessions.ShouldRecord("late@example.org", out var lateDay));
        sessions.WriteFailed("late@example.org", lateDay);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(sessions.TakeDeferred());
    }

    [Fact]
    public void A_held_person_who_comes_back_is_written_once_whichever_path_gets_there_first()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        Assert.True(sessions.ShouldRecord("first@example.org", out var day));
        sessions.WriteFailed("first@example.org", day);
        Assert.False(sessions.ShouldRecord("back@example.org", out _));
        clock.Advance(SessionStarts.PauseAfterFailure + TimeSpan.FromSeconds(1));

        // The two paths race for the same person on many threads: exactly one of them gets to write.
        var wins = 0;
        Parallel.For(0, 64, i =>
        {
            if (i % 2 == 0)
            {
                if (sessions.ShouldRecord("back@example.org", out _)) Interlocked.Increment(ref wins);
            }
            else
            {
                Interlocked.Add(ref wins, sessions.TakeDeferred().Count(h => h.Identity == "back@example.org"));
            }
        });
        Assert.Equal(1, wins);
    }

    [Fact]
    public void A_write_that_finishes_after_midnight_counts_for_the_new_day_too()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        // The write begins at 23:59 and finishes after midnight; the store dates it on the new day.
        clock.Advance(TimeSpan.FromHours(15) + TimeSpan.FromMinutes(59));
        Assert.True(sessions.ShouldRecord("person@example.org", out _));
        clock.Advance(TimeSpan.FromMinutes(2));
        sessions.Written("person@example.org");

        // So the person's next request that day must not add a second event with the same date.
        Assert.False(sessions.ShouldRecord("person@example.org", out _));
    }

    [Fact]
    public void Someone_held_before_midnight_who_returns_during_the_pause_is_held_for_the_new_day()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        // 23:58: the write fails. 00:01, still inside the pause: the same person is back.
        clock.Advance(TimeSpan.FromHours(15) + TimeSpan.FromMinutes(58));
        Assert.True(sessions.ShouldRecord("person@example.org", out var yesterday));
        sessions.WriteFailed("person@example.org", yesterday);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.False(sessions.ShouldRecord("person@example.org", out _));

        // After the pause it is today's visit that is handed over, not dropped with yesterday's.
        clock.Advance(SessionStarts.PauseAfterFailure);
        var held = Assert.Single(sessions.TakeDeferred());
        Assert.Equal(yesterday.AddDays(1), held.Day);
    }

    [Fact]
    public async Task A_sink_that_times_out_by_itself_is_a_store_failure_not_a_departed_browser()
    {
        var events = new RecordingEventLog { TimingOut = true };
        var clock = new FakeTime();
        using var factory = Hosted(events, clock);
        using var client = factory.CreateClient();

        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(new Uri(Home, UriKind.Relative))).StatusCode);

        // Paused after the first attempt, exactly as for any other failure of the store.
        Assert.Equal(1, events.Attempts);
    }

    [Fact]
    public void A_cancelled_write_holds_the_person_without_pausing_anyone()
    {
        var clock = new FakeTime();
        var sessions = new SessionStarts(clock);

        Assert.True(sessions.ShouldRecord("gone@example.org", out var day));
        sessions.NotWritten("gone@example.org", day);

        Assert.True(sessions.ShouldRecord("next@example.org", out _)); // not paused
        Assert.Equal("gone@example.org", Assert.Single(sessions.TakeDeferred()).Identity);
    }

    [Fact]
    public async Task A_person_holding_only_some_other_role_is_turned_away_and_gets_no_session_start()
    {
        var events = new RecordingEventLog();
        using var factory = Hosted(events).WithServices(s => s.AddScoped<IAccessResolver, OtherRoleOnly>());
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        var response = await client.GetAsync(new Uri(Home, UriKind.Relative));

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(Starts(events));
    }

    private sealed class OtherRoleOnly : IAccessResolver
    {
        public Task<IReadOnlyCollection<string>> ResolveRolesAsync(System.Security.Claims.ClaimsPrincipal user, CancellationToken ct) =>
            Task.FromResult<IReadOnlyCollection<string>>(["report-reader"]);
    }

    private sealed class RecordingEventLog : IEventLog
    {
        private readonly List<AppEvent> _written = [];
        private int _attempts;

        public bool Failing { get; set; }
        public bool TimingOut { get; set; }
        public int Attempts => _attempts;

        public IReadOnlyList<AppEvent> Written
        {
            get { lock (_written) return [.. _written]; }
        }

        public Task WriteAsync(AppEvent appEvent, CancellationToken ct = default)
        {
            if (appEvent.Action == SessionStarts.Action) Interlocked.Increment(ref _attempts);
            if (TimingOut) throw new TaskCanceledException("The sink's own timeout.");
            if (Failing) throw new InvalidOperationException("The event store is down.");
            lock (_written) _written.Add(appEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 5, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public void Advance(TimeSpan by) => _now += by;
    }
}
