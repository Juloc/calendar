using System.Globalization;
using Base.Ui;
using Calendar.Pages;
using Calendar.Services;

namespace Calendar.Components;

// The small parts the pages share (base 1.4.0, GUIDE "A component of your own"). Each writes into the buffer; every value is encoded by the writer (SEC-02).

/// <summary>A whole number.</summary>
public sealed class Num(int value) : IComponent
{
    public void Write(ref Html h) => h.Number(value);
}

/// <summary>A length of time in words: "3 Std. 20 Min", "45 Min", "2 Std.".</summary>
public sealed class Duration(int minutes) : IComponent
{
    public void Write(ref Html h)
    {
        var hours = minutes / 60;
        var rest = minutes % 60;
        if (hours > 0 && rest > 0) h.T("dur.hm", ("h", hours), ("m", rest));
        else if (hours > 0) h.T("dur.h", ("h", hours));
        else h.T("dur.m", ("m", rest));
    }

    /// <summary>The same length as plain words, to put into the text of a line (the writer encodes it once there).</summary>
    public static string Words(ref Html h, int minutes)
    {
        var hours = minutes / 60;
        var rest = minutes % 60;
        var key = hours > 0 && rest > 0 ? "dur.hm" : hours > 0 ? "dur.h" : "dur.m";
        return h.Plain(key).Replace("{h}", hours.ToString(CultureInfo.InvariantCulture)).Replace("{m}", rest.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>How long ago a moment was ("4 hours ago"), in the person's language, as old as the page.</summary>
public sealed class Ago(DateTimeOffset at) : IComponent
{
    public void Write(ref Html h) => h.Ago(at);
}

/// <summary>The title of a row of a list as a link to the page of the thing (the row cannot be one link as a whole when it holds a button of its own, such as "Pause"). The words are encoded by the writer.</summary>
public sealed class TitleLink(string href, string text) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.A); h.Set(Attr.Href, href); h.Text(text); h.Close(Tag.A);
    }
}

/// <summary>A line of small words under the title of a row (<c>rm</c>), for a row that has more than the one second line of <see cref="ListRow"/> (how it went lately, a hint).</summary>
public sealed class RowNote(IComponent words) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Span); h.Class("rm"u8); words.Write(ref h); h.Close(Tag.Span);
    }
}

/// <summary>The sentence for one hint about the plan (what the 0.x page wrote in <c>hintText</c>), as plain words for a chip: a busy time without a title has no name.</summary>
public static class HintWords
{
    public static string Of(TextSet set, HintDto w)
    {
        var title = w.Title ?? "";
        var other = w.Other ?? "";
        var anon = string.IsNullOrEmpty(w.Other);
        var key = w.Kind switch { "overlap" => anon ? "hint.overlap.anon" : "hint.overlap", "buffer" => anon ? "hint.buffer.anon" : "hint.buffer", _ => "hint.unplaced" };
        var why = w.Kind is "overlap" or "buffer" ? "" : set.Has("plan.why." + other) ? DateWords.Plain(set, "plan.why." + other) : other;
        return DateWords.Say(set, key, ("a", title), ("b", other), ("min", w.Minutes.ToString(CultureInfo.InvariantCulture)), ("buf", w.Buffer.ToString(CultureInfo.InvariantCulture)), ("why", why));
    }
}
