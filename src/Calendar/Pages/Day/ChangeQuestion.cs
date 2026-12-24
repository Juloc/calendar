using Base.Ui;

namespace Calendar.Pages;

/// <summary>
/// The question asked at the moment of a step, never before: which dates of a series it reaches (one choice below the other; only one possible: a sentence, no radio button) and what the guests are told. The choices, then why one is
/// missing, then the guests' sentence, then the buttons. It is a small dialog whose form posts the same address again with
/// <paramref name="keep"/> (what the person had entered, as hidden fields: the server checks all of it again) and the answers <c>scope</c> and <c>notify</c>. Without script it is a page in between. It holds plain values only, so any
/// page of an entry can ask it (a change, a delete, a move).
/// </summary>
internal sealed class ChangeQuestion(string titleKey, string action, string closeHref, IReadOnlyList<(string Name, string Value)> keep) : IComponent
{
    private static readonly string[] None = [];

    /// <summary>The dates on offer ("this", "following", "all"), the first one chosen; empty: it is not asked.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = None;

    /// <summary>Guests would hear of it: the person says whether Google tells them. Neither answer is chosen for them.</summary>
    public bool Guests { get; init; }

    /// <summary>A delete: the buttons are red and say so.</summary>
    public bool Delete { get; init; }

    /// <summary>Sentences above the choices: what is asked, and why something is not offered.</summary>
    public IReadOnlyList<IComponent> Lines { get; init; } = [];

    /// <summary>Where "Cancel" leads; null: it posts <c>act=back</c>, so the window comes back with what was entered.</summary>
    public string? Back { get; init; }

    public string FormId { get; init; } = EntryForm.Id;

    /// <summary>The question stands over the page it was asked from (<see cref="DialogCard.Over"/>).</summary>
    public bool Over { get; init; }

    public void Write(ref Html h)
    {
        var fields = new List<IComponent>(keep.Count + 2);
        foreach (var (name, value) in keep) fields.Add(new HiddenField(name, value));
        if (Scopes.Count == 1)
        {
            fields.Add(new HiddenField("scope", Scopes[0]));
            fields.Add(new El(Tag.P, new T((Delete ? "entry.ask.delete_only." : "entry.ask.only.") + Scopes[0])));
        }
        else if (Scopes.Count > 1)
        {
            var rows = new CheckRow[Scopes.Count];
            for (var i = 0; i < rows.Length; i++) rows[i] = new CheckRow(Scopes[i], "entry.scope." + Scopes[i], i == 0);
            // a state of its own: what the window posted must not untick the choices
            fields.Add(new CheckList("scope", "entry.scope", FormState.New(), rows) { Single = true });
        }

        IComponent Cancel() => Back is { } href ? new LinkButton(href, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }
            : new Button("common.cancel", ButtonKind.Quiet) { FormId = FormId, Name = "act", Value = "back", IconName = Ic.X, NoValidate = true };
        var body = new List<IComponent> { new Form(action, [.. fields]) { Id = FormId } };
        body.AddRange(Lines);
        if (Guests) body.Add(new El(Tag.P, new T("entry.guests_ask")));
        // with guests the two answers are the end of the foot and "Cancel" its start (an icon on a phone: never more than two keys with words side by side). The answers carry no icon: with one, "Gäste informieren" breaks at 375 px
        IComponent[] start = Guests ? [Cancel()] : [];
        IComponent[] end = Guests
            ? [new Button(Delete ? "entry.guests_silent_delete" : "entry.guests_silent", ButtonKind.Outline) { FormId = FormId, Name = "notify", Value = "none" },
               new Button("entry.guests_tell", Delete ? ButtonKind.Danger : ButtonKind.Primary) { FormId = FormId, Name = "notify", Value = "all" }]
            : [Cancel(), new Button(Delete ? "common.delete" : "common.save", Delete ? ButtonKind.Danger : ButtonKind.Primary) { FormId = FormId, IconName = Delete ? Ic.Trash : Ic.Check }];
        new DialogCard(titleKey, closeHref, [.. body], start, end, 's') { Over = Over }.Write(ref h);
    }
}
