namespace FocusApp.Tasks;

/// Privacy-safe draft for Focus → Task "create-task" (Step 2c): carries only a sanitized title,
/// an optional hex email EntryId, and the source kind ("email" | "web" | "app") — never URLs or file paths.
public sealed record TaskCreateDraft(string Title, string? MailEntryId, string Source);

/// Pure draft and outcome rules for "Make this a task" (Focus + Task step 2c).
/// No WPF dependency so Focus.Tests compiles this directly; TaskCreateRules.Views.cs adds TabBase / OutlookMail overloads.
public static partial class TaskCreateRules
{
    public static TaskCreateDraft FromEmail(string? title, string? mailEntryId) =>
        new(TaskProtocol.CleanTitle(title), TaskProtocol.IsHex(mailEntryId) ? mailEntryId : null, "email");

    public static TaskCreateDraft FromWeb(string? title)
    {
        var cleaned = TaskProtocol.CleanTitle(title);
        if (Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            cleaned = "Web page";
        return new(cleaned, null, "web");
    }

    public static TaskCreateDraft FromApp(string? title) =>
        new(TaskProtocol.CleanTitle(title), null, "app");

    public static TaskCreateDraft ForTab(bool isWeb, bool isEmail, string? title, string? mailEntryId) =>
        isWeb ? FromWeb(title)
        : isEmail ? FromEmail(title, mailEntryId)
        : FromApp(title);

    /// Quiet toast text for the outcome of a Focus → Task create-task call.
    public static string? ToastFor(TaskCallResult result, bool linkedToView) => result.Status switch
    {
        TaskCallStatus.Ok => result.Result is "existing" or "reopened"
            ? (linkedToView ? "Already in Task — linked to this view." : "Already in Task.")
            : "Added to Task.",
        TaskCallStatus.NotRunning => "Task isn't running.",
        TaskCallStatus.NoAnswer => "Task didn't answer.",
        TaskCallStatus.VersionMismatch => "Update Task or Focus.",
        TaskCallStatus.Failed => "Couldn't add task.",
        _ => null,
    };
}
