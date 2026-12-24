using Base.Ui;

namespace Calendar.Pages;

/// <summary>
/// The question before a change of more than one person or date: of a series which dates ("only this one", "this and all following", "all"), with guests whether Google tells them ("inform" or "without telling"). Neither is chosen for the
/// person. It is the same question as in the entry window (<see cref="ChangeQuestion"/>). Its form posts <see cref="Fields"/> again with <c>scope</c> and <c>notify</c>.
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
    public static IComponent Card(string titleKey, string closeHref, string action, IReadOnlyList<(string Name, string Value)> fields, IReadOnlyList<string> scopes, bool guests) =>
        new ChangeQuestion(titleKey, action, closeHref, scopes.Count == 1 ? [.. fields, (Scope, scopes[0])] : fields)
        {
            Scopes = scopes.Count > 1 ? scopes : [], Guests = guests, Back = closeHref, FormId = FormId,          // the choices have their own heading ("Which dates?"): no sentence asks it a second time
        };
}
