using System.Text.Json;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Sync;

namespace Calendar.Tests;

/// <summary>The rules without a database or a network: the sync decisions, the schedule, the queue merge, the scope check, the event JSON.</summary>
public class PureTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static LocalState Local(string? etag = "\"1\"", bool pending = false, bool deleted = false, string title = "Mine") =>
        new(Guid.NewGuid(), title, T0, T0.AddHours(1), false, true, etag, pending, deleted);

    private static GoogleEvent Ev(string status = "confirmed", string? title = "Theirs", string? etag = "\"2\"", DateTimeOffset? start = null) =>
        new("e1", status, title, start ?? T0.AddHours(2), (start ?? T0.AddHours(2)).AddHours(1), false, true, etag, T0, null);

    [Fact]
    public void An_unknown_event_is_created_and_pinned_only_in_the_own_calendar()
    {
        Assert.Equal(new SyncDecision(SyncAction.Create, true, false, null), SyncRules.Decide(true, null, Ev()));       // made on the phone: the person placed it
        Assert.Equal(new SyncDecision(SyncAction.Create, false, false, null), SyncRules.Decide(false, null, Ev()));
        Assert.Equal(SyncAction.Ignore, SyncRules.Decide(true, null, Ev("cancelled")).Action);
    }

    [Fact]
    public void Our_own_echo_is_ignored()
    {
        Assert.Equal(SyncAction.Ignore, SyncRules.Decide(true, Local(etag: "\"2\""), Ev(etag: "\"2\"")).Action);
    }

    [Fact]
    public void An_edit_in_Googles_app_updates_and_pins()
    {
        var d = SyncRules.Decide(true, Local(), Ev());
        Assert.Equal(SyncAction.Update, d.Action);
        Assert.True(d.Pin);
        Assert.Null(d.Lost);
        Assert.False(SyncRules.Decide(false, Local(), Ev()).Pin);          // a read calendar is never pinned
    }

    [Fact]
    public void When_both_sides_changed_Google_wins_and_the_lost_values_are_returned()
    {
        var local = Local(pending: true, title: "My edit");
        var d = SyncRules.Decide(true, local, Ev());
        Assert.Equal(SyncAction.Update, d.Action);
        Assert.True(d.DropPending);
        Assert.Equal(new LostEdit("google_won", "My edit", local.Start, local.End, false), d.Lost);
    }

    [Fact]
    public void A_pending_change_that_equals_Googles_version_loses_nothing()
    {
        var local = Local(pending: true, title: "Theirs") with { Start = T0.AddHours(2), End = T0.AddHours(3) };
        Assert.Null(SyncRules.Decide(true, local, Ev()).Lost);
    }

    [Fact]
    public void Deleted_in_Google_replaces_a_pending_change_and_tells_the_person()
    {
        var d = SyncRules.Decide(true, Local(pending: true), Ev("cancelled"));
        Assert.Equal(SyncAction.SoftDelete, d.Action);
        Assert.True(d.DropPending);
        Assert.Equal("deleted_in_google", d.Lost!.Kind);
        Assert.Null(SyncRules.Decide(true, Local(), Ev("cancelled")).Lost);        // nothing of the person's was lost
        Assert.Equal(SyncAction.Ignore, SyncRules.Decide(true, Local(deleted: true), Ev("cancelled")).Action);
    }

    [Fact]
    public void What_the_person_deleted_here_is_not_brought_back_by_a_read()
    {
        Assert.Equal(SyncAction.Ignore, SyncRules.Decide(true, Local(deleted: true), Ev()).Action);
    }

    [Fact]
    public void The_interval_doubles_when_nothing_changes_up_to_a_cap_and_after_a_quota_answer()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), SyncRules.Interval(true, true, 0, false));
        Assert.Equal(TimeSpan.FromSeconds(120), SyncRules.Interval(true, true, 1, false));
        Assert.Equal(TimeSpan.FromSeconds(300), SyncRules.Interval(true, true, 6, false));          // cap while open
        Assert.Equal(TimeSpan.FromSeconds(600), SyncRules.Interval(true, false, 0, false));
        Assert.Equal(TimeSpan.FromSeconds(300), SyncRules.Interval(false, true, 0, false));
        Assert.Equal(TimeSpan.FromSeconds(900), SyncRules.Interval(false, true, 5, false));
        Assert.True(SyncRules.Interval(true, true, 0, true) > SyncRules.Interval(true, true, 0, false));
    }

    [Fact]
    public void Only_events_near_today_are_stored()
    {
        Assert.True(SyncRules.InWindow(T0, T0, T0.AddHours(1)));
        Assert.False(SyncRules.InWindow(T0, T0.AddDays(-30), T0.AddDays(-30).AddHours(1)));
        Assert.False(SyncRules.InWindow(T0, T0.AddDays(200), T0.AddDays(200).AddHours(1)));
        Assert.True(SyncRules.InWindow(T0, T0.AddDays(-30), T0.AddDays(30)));                       // a long event that spans today
    }

    [Theory]
    [InlineData(null, "insert", "insert")]
    [InlineData("insert", "update", "insert")]
    [InlineData("insert", "delete", "none")]       // never sent: never existed at Google
    [InlineData("update", "delete", "delete")]
    [InlineData("update", "update", "update")]
    [InlineData("delete", "update", "delete")]
    public void The_outbox_keeps_one_merged_row_per_entry(string? existing, string wanted, string expected) =>
        Assert.Equal(expected, EntryStore.MergeOp(existing, wanted));

    [Fact]
    public void Retries_wait_longer_and_never_more_than_ten_minutes()
    {
        var rng = new Random(1);
        Assert.InRange(GoogleWriter.Backoff(0, rng).TotalSeconds, 1, 2.01);
        Assert.InRange(GoogleWriter.Backoff(3, rng).TotalSeconds, 8, 9.01);
        Assert.InRange(GoogleWriter.Backoff(40, rng).TotalSeconds, 600, 601.01);
    }

    [Fact]
    public void The_scopes_asked_for_are_the_three_and_nothing_more()
    {
        Assert.Equal(4, GoogleScopes.Wanted.Length);
        Assert.Equal([GoogleScopes.CalendarList, GoogleScopes.EventsRead, GoogleScopes.AppCreated, GoogleScopes.EventsOwned], GoogleScopes.Wanted);       // the base compares the grant with these at the connect (outside.scope)
        Assert.DoesNotContain(GoogleScopes.Wanted, s => s.EndsWith("/auth/calendar") || s.EndsWith("/auth/calendar.events"));
    }

    [Fact]
    public void An_event_is_written_with_title_time_busy_and_two_private_marks_only()
    {
        var id = Guid.NewGuid();
        var body = EventJson.Body(id, "Dentist (example)", T0, T0.AddHours(1), false, true, TimeZoneInfo.Utc, "UTC");
        Assert.Equal(["summary", "start", "end", "transparency", "extendedProperties"], body.Select(p => p.Key));
        Assert.Equal(id.ToString(), body["extendedProperties"]!["private"]![EventJson.EntryKey]!.GetValue<string>());
        Assert.Equal("opaque", body["transparency"]!.GetValue<string>());
        var back = EventJson.Parse(JsonDocument.Parse("{\"id\":\"x\"," + body.ToJsonString()[1..]).RootElement, TimeZoneInfo.Utc);
        Assert.Equal((T0, T0.AddHours(1), id.ToString()), (back.Start, back.End, back.CalEntry));
    }

    [Fact]
    public void An_all_day_event_covers_the_local_day()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var ev = EventJson.Parse(JsonDocument.Parse("""{"id":"d","start":{"date":"2026-12-24"},"end":{"date":"2026-12-25"},"summary":"Holiday (example)"}""").RootElement, zone);
        Assert.True(ev.AllDay);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.FromHours(1)), ev.Start);
        Assert.Equal(TimeSpan.FromDays(1), ev.End - ev.Start);
    }

    [Fact]
    public void Text_from_outside_loses_control_characters_and_is_capped()
    {
        Assert.Equal("ab c", EventJson.Clean("a\u0000b\u0007\nc"));
        Assert.Equal(500, EventJson.Clean(new string('x', 10_000)).Length);
        Assert.Equal("", EventJson.Clean(null));
    }

    [Fact]
    public void An_event_that_cannot_be_read_is_skipped_not_thrown()
    {
        var zone = TimeZoneInfo.Utc;
        Assert.Null(EventJson.TryParse(JsonDocument.Parse("""{"id":"a","start":{"dateTime":"0001-01-01T00:00:00+14:00"},"end":{"dateTime":"0001-01-01T01:00:00+14:00"}}""").RootElement, zone));
        Assert.Null(EventJson.TryParse(JsonDocument.Parse("""{"id":"a","start":{"date":"not a date"},"end":{"date":"x"}}""").RootElement, zone));
        Assert.Null(EventJson.TryParse(JsonDocument.Parse("""{"start":{"date":"2026-12-01"}}""").RootElement, zone));
        Assert.NotNull(EventJson.TryParse(JsonDocument.Parse("""{"id":"a","start":{"date":"2026-12-01"},"end":{"date":"2026-12-02"}}""").RootElement, zone));
        // the id of a skipped event is still known, so a full read does not take it for deleted
        Assert.Equal("a", EventJson.IdOf(JsonDocument.Parse("""{"id":"a","start":{"date":"not a date"},"end":{"date":"x"}}""").RootElement));
        Assert.Null(EventJson.IdOf(JsonDocument.Parse("""{"start":{"date":"2026-12-01"}}""").RootElement));
        Assert.Null(EventJson.IdOf(JsonDocument.Parse("""{"id":""}""").RootElement));
        Assert.Null(EventJson.IdOf(JsonDocument.Parse("""{"id":7}""").RootElement));
        Assert.Null(EventJson.IdOf(JsonDocument.Parse("""[1]""").RootElement));
    }

    [Fact]
    public void The_throttle_lets_one_call_through_per_wait()
    {
        var clock = new Base.Core.ManualTime(DateTimeOffset.UtcNow);
        var t = new Throttle(clock);
        var me = Guid.NewGuid();
        Assert.Equal(0, t.Check(me, "sync", TimeSpan.FromSeconds(10)));
        Assert.InRange(t.Check(me, "sync", TimeSpan.FromSeconds(10)), 1, 10);
        Assert.Equal(0, t.Check(Guid.NewGuid(), "sync", TimeSpan.FromSeconds(10)));         // another person
        Assert.Equal(0, t.Check(me, "refresh", TimeSpan.FromSeconds(10)));                  // another kind
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(0, t.Check(me, "sync", TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Times_from_Google_with_an_offset_become_UTC_because_the_database_takes_nothing_else()
    {
        var ev = EventJson.Parse(JsonDocument.Parse("""{"id":"o","start":{"dateTime":"2026-12-10T10:00:00+01:00"},"end":{"dateTime":"2026-12-10T11:00:00+01:00"},"summary":"x"}""").RootElement, TimeZoneInfo.Utc);
        Assert.Equal(TimeSpan.Zero, ev.Start!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, ev.End!.Value.Offset);
        Assert.Equal(9, ev.Start.Value.Hour);
    }
}
