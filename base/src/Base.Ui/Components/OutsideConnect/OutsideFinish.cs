namespace Base.Ui;

/// <summary>
/// The last step of a connect, without a hidden press (decision 1054): the landing page of an app writes it for <c>?outside=…&amp;result=ready</c>. It says that the account is being connected and presses its own button (<see cref="AutoStart"/>), a POST
/// with the session's form token like any form; without script it is one big button. The page finishes with <c>FinishOutsideConnect</c> when the field <c>do</c> is <see cref="Step"/>. On a page that is written again after a post (a finish that failed) nothing
/// starts by itself: the form stands there with the error and waits for a press.
/// </summary>
public sealed class OutsideFinish(string postPath) : IComponent
{
    /// <summary>The name of the provider, for the words.</summary>
    public string Name { get; init; } = "Google";

    /// <summary>The value of the field <c>do</c> the page's post reads.</summary>
    public string Step { get; init; } = "finish";

    /// <summary>The form waits for a press even with script (the catalogue's example).</summary>
    public bool Paused { get; init; }

    public void Write(ref Html h)
    {
        var again = h.Posted is { Entered: true };          // written after a post: never a second try by itself
        IComponent form = new Form(postPath, new HiddenField("do", Step), new Button("outside.finish", ButtonKind.Primary) { Wide = true, Words = [("name", Name)] });
        if (again) { form.Write(ref h); return; }
        new El(Tag.P, new Say("outside.finishing", ("name", Name))).Class("muted").Write(ref h);
        new AutoStart(form) { Paused = Paused }.Write(ref h);
    }
}
