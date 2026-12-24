using System.Globalization;

namespace Calendar.Views;

/// <summary>
/// The colour of a calendar (0 to 9, the category colours of the base). Pure code. A Google colour is put on the nearest one in the OKLab space, where equal distances look equally different;
/// lightness counts half, so a pale and a full tone of one hue land on the same colour. The ten targets are the light-theme values of <c>--cat-0</c> to <c>--cat-9</c> (base/src/Base.Ui/Kit/tokens.css).
/// </summary>
public static class CalendarColours
{
    public const int Count = 10;

    // lightness, chroma, hue of --cat-0 to --cat-9
    private static readonly (double L, double C, double H)[] Cats =
    [
        (0.66, 0.17, 255), (0.81, 0.16, 78), (0.72, 0.18, 150), (0.70, 0.19, 350), (0.76, 0.13, 200), (0.75, 0.18, 52), (0.64, 0.19, 300), (0.84, 0.19, 128), (0.68, 0.19, 25), (0.70, 0.11, 62),
    ];

    /// <summary>
    /// The colour of an entry: the colour chosen for the entry, else that of where it comes from (<see cref="OfSource"/>), which the box of the calendar list uses too.
    /// </summary>
    public static int OfEntry(Calendar.Entries.EntryDto e) => e.Color switch
    {
        // the eight colours of the entry sheet (Google's names) on the kit's nearest category colour; the kit has no grey, so graphite takes caramel
        "blueberry" => 0, "banana" => 1, "basil" => 2, "peacock" => 4, "tangerine" => 5, "grape" => 6, "tomato" => 8, "graphite" => 9,
        _ => OfSource(e.Origin, e.Kind, e.Readonly, e.CalendarCat),
    };

    /// <summary>
    /// The stripe of an entry that has a colour of its own: the colour of its calendar (as the box of the calendar list shows it), when the two differ; else null.
    /// </summary>
    public static int? Edge(Calendar.Entries.EntryDto e) => OfSource(e.Origin, e.Kind, e.Readonly, e.CalendarCat) is var calendar && calendar != OfEntry(e) ? calendar : null;

    /// <summary>
    /// The colour of a source of entries. Routines, tasks, fixed dates (also birthdays and feeds) and what the family shares have their own; anything else is its calendar's (<paramref name="calendar"/>, from <see cref="OfCalendar"/>).
    /// </summary>
    public static int OfSource(string origin, string kind, bool readOnly, int? calendar) => origin switch
    {
        "family" => 3,
        "fixed" => kind == "birthday" ? 8 : 1,
        "routine" => 2,
        "task" => 5,
        _ => calendar ?? (readOnly ? 6 : 0),
    };

    /// <summary>The colour of a calendar: the person's choice or the nearest to Google's (<see cref="Of"/>), else blue for one the app made and purple for another.</summary>
    public static int OfCalendar(int? colour, bool made) => colour ?? (made ? 0 : 6);

    /// <summary>The colour of a calendar: the person's choice, else the nearest to Google's, else null (the app's own rule by where an entry comes from).</summary>
    public static int? Of(int? choice, string? googleHex) => choice ?? Nearest(googleHex);

    /// <summary>The nearest category colour of "#rrggbb"; null for anything else.</summary>
    public static int? Nearest(string? hex)
    {
        if (!TryLab(hex, out var l, out var a, out var b)) return null;
        var best = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < Cats.Length; i++)
        {
            var (cl, c, h) = Cats[i];
            var (ca, cb) = (c * Math.Cos(h * Math.PI / 180), c * Math.Sin(h * Math.PI / 180));
            var (dl, da, db) = ((l - cl) * 0.5, a - ca, b - cb);
            var distance = dl * dl + da * da + db * db;
            if (distance < bestDistance) (best, bestDistance) = (i, distance);
        }
        return best;
    }

    /// <summary>A lower-case "#rrggbb" as Google writes it, or null.</summary>
    public static string? Clean(string? hex) => TryLab(hex, out _, out _, out _) ? hex!.ToLowerInvariant() : null;

    private static bool TryLab(string? hex, out double l, out double a, out double b)
    {
        l = a = b = 0;
        if (hex is not { Length: 7 } || hex[0] != '#' || !int.TryParse(hex.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)) return false;
        static double Linear(int v) { var c = v / 255.0; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
        var (r, g, bl) = (Linear((rgb >> 16) & 255), Linear((rgb >> 8) & 255), Linear(rgb & 255));
        // OKLab (Ottosson): linear sRGB to cone responses, their cube roots, to lightness and two colour axes
        var x = Math.Cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * bl);
        var y = Math.Cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * bl);
        var z = Math.Cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * bl);
        l = 0.2104542553 * x + 0.7936177850 * y - 0.0040720468 * z;
        a = 1.9779984951 * x - 2.4285922050 * y + 0.4505937099 * z;
        b = 0.0259040371 * x + 0.7827717662 * y - 0.8086757660 * z;
        return true;
    }
}
