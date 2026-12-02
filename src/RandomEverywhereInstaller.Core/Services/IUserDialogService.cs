namespace RandomEverywhereInstaller.Core.Services;

/// <summary>One line of a multiple-choice dialog: what it does (Title), what it means (Detail) and whether it is offered ticked.</summary>
public sealed record DialogChoice(string Id, string Title, string Detail, bool IsChecked, bool IsDestructive = false);

public interface IUserDialogService
{
    bool Confirm(string title, string message);
    /// <summary>The same question with its own button names (for example Continue anyway / Exit).</summary>
    bool Confirm(string title, string message, string acceptLabel, string cancelLabel) => Confirm(title, message);
    void ShowError(string title, string message);
    void ShowInformation(string title, string message);
    /// <summary>Release notes (Markdown): an implementation with a window shows them formatted; the default is the plain information dialog.</summary>
    void ShowNotes(string title, string markdown) => ShowInformation(title, markdown);

    /// <summary>Lets the user tick any of the choices; returns the ids ticked, or null when cancelled.
    /// Without a dialog of its own an implementation asks once for the choices that are ticked by default.</summary>
    IReadOnlyList<string>? Choose(string title, string intro, IReadOnlyList<DialogChoice> choices) => ChooseByConfirmation(this, title, intro, choices);

    /// <summary>The fallback of a dialog without a choice window of its own: one confirmation naming the choices ticked by default. Static, so an implementation can use it without dispatching back to itself (issue 122).</summary>
    static IReadOnlyList<string>? ChooseByConfirmation(IUserDialogService dialogs, string title, string intro, IReadOnlyList<DialogChoice> choices)
    {
        var offered = choices.Where(choice => choice.IsChecked).ToArray();
        return dialogs.Confirm(title, intro + Environment.NewLine + string.Join(Environment.NewLine, offered.Select(choice => "- " + choice.Title)))
            ? offered.Select(choice => choice.Id).ToArray() : null;
    }
}
