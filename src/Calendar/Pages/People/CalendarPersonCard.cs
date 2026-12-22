using System.Globalization;
using Base.Ui;
using Base.Web;
using Calendar.Google;

namespace Calendar.Pages;

/// <summary>
/// The calendar's card on base's person page (<c>/people/{id}</c>, decision 866; base asks the permission before): whether Google is connected and how many calendars the person shares with the family. Nothing private: no account, no calendar names.
/// </summary>
public sealed class CalendarPersonCard(GoogleStore google) : IPersonCard
{
    public async ValueTask<IComponent?> LoadAsync(PageContext c, Guid personId)
    {
        var connection = await google.GetConnectionAsync(personId);
        var shared = (await google.ListCalendarsAsync(personId)).Count(k => k.Chosen && k.SharedWithFamily && k.FamilyVisibility != "none");
        var state = connection is null ? "person.google_no" : connection.Status == "needs_reconnect" ? "person.google_lost" : "person.google_yes";
        return new Card("person.calendar", new RowList(
            new ListRow(null, new T("person.google"), null, new T(state)),
            new ListRow(null, new T("person.shared"), null, new Text(shared.ToString(CultureInfo.InvariantCulture)))));
    }
}
