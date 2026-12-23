namespace Base.Ui;

/// <summary>
/// A button that opens the browser's print (decision 951): on paper or as a PDF, with the look of print.css. Only a script can print, so the button is written hidden and <c>PrintButton.js</c> shows it: without script it is not drawn.
/// </summary>
public sealed class PrintButton(string labelKey = "print.label") : IComponent
{
    public string IconName { get; init; } = Ic.Printer;
    public ButtonKind Kind { get; init; } = ButtonKind.Neutral;

    /// <summary>The id of the button, so a key of <see cref="PageKeys"/> can press it.</summary>
    public string? Id { get; init; }

    public void Write(ref Html h)
    {
        h.Use("c/PrintButton.js");
        h.Open(Tag.BPrint); h.Flag(Attr.Hidden);
        h.Open(Tag.Button); ButtonLook.Classes(ref h, Kind, iconOnly: false, wide: false); h.Set(Attr.Type, "button"); if (Id is not null) h.Set(Attr.Id, Id);
        ButtonLook.Content(ref h, labelKey, IconName, false);
        ButtonLook.Inside(ref h, labelKey, IconName, false);
        h.Close(Tag.Button);
        h.Close(Tag.BPrint);
    }
}
