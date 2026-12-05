using System.Globalization;
using System.Text;
using Calendar.Google;

namespace Calendar.Fixed;

/// <summary>
/// Calendar feeds for tests and local runs (made-up dates, no network), served under /standin/feeds/ with the same guards as the stand-in for Google:
/// only when it is switched on (Development and the environment variable) and only to connections from this machine or a private network.
/// </summary>
public static class StandInFeeds
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var time = app.ServiceProvider.GetRequiredService<TimeProvider>();
        DateTime Today() => time.GetUtcNow().UtcDateTime.Date;     // CODE-05: the clock is the TimeProvider
        var g = app.MapGroup("/standin/feeds");
        g.AddEndpointFilter(async (ctx, next) => GoogleStandIn.IsLocalConnection(ctx.HttpContext) ? await next(ctx) : Results.NotFound());
        g.MapGet("/{name}.ics", (string name, HttpContext c) => name switch
        {
            "waste" => Ics(Waste(Today())),
            "holidays" => Ics(Holidays(Today())),
            "broken" => Results.Text("this is not a calendar", "text/plain"),
            "huge" => Ics("BEGIN:VCALENDAR\r\n" + string.Concat(Enumerable.Repeat("X-FILLER:" + new string('a', 1000) + "\r\n", 1100)) + "END:VCALENDAR\r\n"),
            "forever" => Ics(Forever()),
            "complex" => Ics(Complex()),
            "bad-item" => Ics(BadItem(Today())),
            "private-redirect" => Results.Redirect("http://169.254.169.254/latest/meta-data/"),
            "local-redirect" => Results.Redirect("/standin/feeds/waste.ics"),
            "loop" => Results.Redirect("/standin/feeds/loop.ics"),
            _ => Results.NotFound(),
        });
    }

    private static IResult Ics(string text) => Results.Text(text, "text/calendar; charset=utf-8");

    private static string D(DateTime d) => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string Wrap(params string[] events) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//standin//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";

    /// <summary>Waste collection every second Tuesday, one week skipped (made up).</summary>
    private static string Waste(DateTime today)
    {
        var tuesday = today.AddDays(-(((int)today.DayOfWeek + 5) % 7) - 14);     // a Tuesday two weeks back
        return Wrap($"BEGIN:VEVENT\r\nUID:waste-1@standin.example.com\r\nSUMMARY:Waste collection (example)\r\nDTSTART;VALUE=DATE:{D(tuesday)}\r\nRRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=TU\r\nEXDATE;VALUE=DATE:{D(tuesday.AddDays(28))}\r\nEND:VEVENT\r\n");
    }

    /// <summary>Public holidays and school holidays, one with a folded line, escapes and a control character in the title.</summary>
    private static string Holidays(DateTime today)
    {
        return Wrap(
            $"BEGIN:VEVENT\r\nUID:h1@standin.example.com\r\nSUMMARY:Public holiday (example)\r\nDTSTART;VALUE=DATE:{D(today.AddDays(3))}\r\nEND:VEVENT\r\n",
            $"BEGIN:VEVENT\r\nUID:h2@standin.example.com\r\nSUMMARY:School holidays\\, first part\\; made up\r\n  (folded line)\u0007\r\nDTSTART;VALUE=DATE:{D(today.AddDays(10))}\r\nDTEND;VALUE=DATE:{D(today.AddDays(17))}\r\nEND:VEVENT\r\n",
            $"BEGIN:VEVENT\r\nUID:h3@standin.example.com\r\nSUMMARY:Yearly date (example)\r\nDTSTART;VALUE=DATE:{today.Year - 3}{today.AddDays(20):MMdd}\r\nRRULE:FREQ=YEARLY\r\nEND:VEVENT\r\n");
    }

    /// <summary>Endless recurrences from long ago: they must be jumped to the window and bounded.</summary>
    private static string Forever() => Wrap(
        "BEGIN:VEVENT\r\nUID:f1@standin.example.com\r\nSUMMARY:Daily since 1990\r\nDTSTART:19900101T080000Z\r\nDTEND:19900101T083000Z\r\nRRULE:FREQ=DAILY\r\nEND:VEVENT\r\n",
        "BEGIN:VEVENT\r\nUID:f2@standin.example.com\r\nSUMMARY:Huge count\r\nDTSTART:19900101T080000Z\r\nRRULE:FREQ=DAILY;COUNT=100000\r\nEND:VEVENT\r\n");

    /// <summary>A feed made to cost a reader a lot: thousands of events with rules that have no candidates or are counted from long ago.</summary>
    private static string Complex()
    {
        var rules = new[] { "FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30", "FREQ=DAILY;COUNT=100000", "FREQ=YEARLY;COUNT=100000;BYMONTH=1,2,3,4,5,6,7,8,9,10,11,12;BYDAY=MO,TU,WE,TH,FR,SA,SU" };
        var sb = new StringBuilder("BEGIN:VCALENDAR\r\n");
        for (var i = 0; i < 4000; i++) sb.Append($"BEGIN:VEVENT\r\nUID:c{i}@standin.example.com\r\nSUMMARY:C{i}\r\nDTSTART:19000101T080000Z\r\nRRULE:{rules[i % 3]}\r\nEND:VEVENT\r\n");
        return sb.Append("END:VCALENDAR\r\n").ToString();
    }

    /// <summary>One event that cannot be read and one that can.</summary>
    private static string BadItem(DateTime today) => Wrap(
        "BEGIN:VEVENT\r\nUID:b1@standin.example.com\r\nSUMMARY:Broken date\r\nDTSTART:00010101T000000\r\nDTEND:99991231T235959\r\nEND:VEVENT\r\n",
        $"BEGIN:VEVENT\r\nUID:b2@standin.example.com\r\nSUMMARY:Still fine (example)\r\nDTSTART;VALUE=DATE:{D(today.AddDays(2))}\r\nEND:VEVENT\r\n");
}
