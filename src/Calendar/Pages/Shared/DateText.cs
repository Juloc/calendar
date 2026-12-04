using System.Globalization;
using Base.Ui;

namespace Calendar.Pages;

/// <summary>
/// STOPGAP until base fixes: the date field of the base (<c>ControlKind.Date</c>) is the browser's <c>input type=date</c>, which follows the browser's language, not the app's. Until the base has a date field that follows the
/// language of the page, a date is a short text field in the page's own pattern (<c>07.12.2026</c> in German, <c>2026-12-07</c> in English); both patterns are read in either language.
/// </summary>
internal static class DateText
{
    public static string Format(TextSet set, DateOnly d) =>
        DateWords.Say(set, "date.format", ("d", d.Day.ToString("00", CultureInfo.InvariantCulture)), ("m", d.Month.ToString("00", CultureInfo.InvariantCulture)), ("y", d.Year.ToString("0000", CultureInfo.InvariantCulture)));

    public static DateOnly? Parse(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), ["d.M.yyyy", "dd.MM.yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2001 and <= 2099 ? d : null;
}
