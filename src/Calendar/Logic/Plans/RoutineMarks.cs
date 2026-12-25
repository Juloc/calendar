using Base.Ui;

namespace Calendar.Plans;

/// <summary>What a routine looks like: a category colour (0 to 9) and a symbol.</summary>
public readonly record struct RoutineMark(int Colour, string Icon);

/// <summary>What is stored of a routine's mark, with its title: the input of <see cref="RoutineMarks.Effective"/>.</summary>
public sealed record StoredMark(Guid Id, string Title, int? Colour, string? Icon);

/// <summary>
/// The colour and symbol of a routine that has none of its own (ARCHITECTURE.md 4.8). Pure: the same routines in the same order give the same marks. A colour is the next free one in the order of creation (never red, which the
/// app keeps for what is wrong; one is used twice only when all nine are taken); the symbol follows a word of the title, German or English, else the neutral one.
/// </summary>
public static class RoutineMarks
{
    /// <summary>The symbols a routine can have: names of the base's icon sprite.</summary>
    public static readonly IReadOnlyList<string> Icons =
    [
        Ic.CheckCircle, Ic.MapPin, Ic.Book, Ic.Bolt, Ic.Activity, Ic.Music, Ic.Spark, Ic.Timer, Ic.Moon, Ic.Sun, Ic.Heart, Ic.Star, Ic.Target, Ic.Steps, Ic.Trophy,
    ];

    public const string NeutralIcon = Ic.CheckCircle;

    /// <summary>The order the colours are given in; 8 (coral, the kit's red) is left out.</summary>
    private static readonly int[] Order = [0, 2, 4, 6, 5, 3, 1, 9, 7];

    // in the order of the plan: the first word that is in the title wins. German words are stems (they stand in compounds), English ones must begin a word
    private static readonly (string Icon, string[] Stems, string[] Words)[] Keywords =
    [
        (Ic.MapPin, ["spazier"], ["walk"]),
        (Ic.Book, ["lesen"], ["read"]),
        (Ic.Bolt, ["training"], ["sport", "train"]),
        (Ic.Activity, ["dehnen", "yoga"], ["stretch"]),
        (Ic.Music, ["klavier", "gitarre", "üben"], ["piano", "guitar", "practise", "practice"]),
        (Ic.Spark, ["putzen"], ["clean"]),
        (Ic.Timer, ["pause"], ["break"]),
        (Ic.Moon, ["schlaf", "abend"], ["sleep", "evening"]),
    ];

    public static string IconFor(string title)
    {
        var text = title.ToLowerInvariant();
        var words = text.Split([' ', '-', '/', ',', '.', '(', ')', '+', '&'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var (icon, stems, begins) in Keywords)
            if (stems.Any(text.Contains) || words.Any(w => begins.Any(b => w.StartsWith(b, StringComparison.Ordinal)))) return icon;
        return NeutralIcon;
    }

    /// <summary>The mark of every routine given, which must come in the order of creation.</summary>
    public static Dictionary<Guid, RoutineMark> Effective(IReadOnlyList<StoredMark> byCreation)
    {
        var used = Order.ToDictionary(c => c, _ => 0);
        foreach (var r in byCreation) if (r.Colour is { } own && used.ContainsKey(own)) used[own]++;
        var marks = new Dictionary<Guid, RoutineMark>(byCreation.Count);
        foreach (var r in byCreation)
        {
            var colour = r.Colour ?? Order.MinBy(c => used[c]);          // MinBy takes the first of the least used: a free one while there is one
            if (r.Colour is null) used[colour]++;
            marks[r.Id] = new(colour, r.Icon is { } i && Icons.Contains(i) ? i : IconFor(r.Title));
        }
        return marks;
    }
}
