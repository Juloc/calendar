using Base.Ui;

namespace Calendar.Pages;

/// <summary>
/// The question before a change of more than one person or date: of a series which dates ("only this one", "this and all following", "all"), with guests whether Google tells them ("inform" or "without telling"). Neither is chosen for the
/// person. A dialog card: with script it opens over the page, without it is a page of its own. Its form posts <see cref="Fields"/> again with <c>scope</c> and <c>notify</c>.
/// </summary>
internal static class MoveQuestion
{
    public const string FormId = "move-question", Scope = "scope", Notify = "notify";

    /// <summary>The answer about the guests, or none.</summary>
    public static string? NotifyOf(FormData form) => form.Get(Notify) is "all" or "none" ? form.Get(Notify) : null;

    /// <param name="titleKey">The dialog's title.</param>
    /// <param name="closeHref">Where "Cancel" leads (without script).</param>
    /// <param name="action">Where the answer posts.</param>
    /// <param name="fields">What the post carries along, so the answer is the same request again.</param>
    /// <param name="scopes">The dates that can be changed (<c>this</c>, <c>following</c>, <c>all</c>); empty or one: nothing to choose.</param>
    /// <param name="guests">Whether the entry has guests.</param>
    /// <param name="state">The page's form state.</param>
    public static DialogCard Card(string titleKey, string closeHref, string action, IReadOnlyList<(string Name, string Value)> fields, IReadOnlyList<string> scopes, bool guests, FormState state)
    {
        var form = new List<IComponent>(fields.Count + 1);
        foreach (var (name, value) in fields) form.Add(new HiddenField(name, value));
        var body = new List<IComponent>(2);
        var buttons = new List<IComponent> { new LinkButton(closeHref, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X } };
        if (guests)
        {
            body.Add(new Notice("warn", new T("entry.guests_ask")));
            if (scopes.Count > 1) form.Add(new FormSelect(Scope, "entry.scope", state, [.. scopes.Select(s => new Choice(s, "entry.scope." + s))], scopes[0]));
            else if (scopes.Count == 1) form.Add(new HiddenField(Scope, scopes[0]));
            buttons.Add(new Button("entry.guests_silent", ButtonKind.Outline) { FormId = FormId, Name = Notify, Value = "none" });
            buttons.Add(new Button("entry.guests_tell", ButtonKind.Primary) { FormId = FormId, Name = Notify, Value = "all", IconName = Ic.Check });
        }
        else
        {
            body.Add(new Muted("move.series"));
            buttons.AddRange(scopes.Select(s => (IComponent)new Button("entry.scope." + s, ButtonKind.Primary) { FormId = FormId, Name = Scope, Value = s }));
        }
        body.Add(new Form(action, [.. form]) { Id = FormId });
        return new DialogCard(titleKey, closeHref, [.. body], [], [.. buttons]);
    }
}
