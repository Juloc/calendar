using System.Text.Json;
using System.Text.Json.Nodes;

namespace Calendar.Google;

/// <summary>
/// What waits in the outbox beside the entry itself (<c>outbox.google</c>): for a calendar of the person's own the app did not make, always; for a calendar of the app only when the guests are to be told, the AI wrote, or a series was split.
/// <c>Kind</c> says the step, <c>By</c> who asked (<c>person</c> or <c>ai</c>), <c>Notify</c> what the person chose for the guests (<c>all</c> or <c>none</c>; null: nothing was asked, nothing is sent), <c>Fields</c> what changed.
/// A series step names the master (<c>Target</c>), the version of it that was read (<c>Etag</c>), what is sent (<c>Body</c>), what a new event holds (<c>Insert</c>), what the rule was (<c>Back</c>) and the journal row that keeps the way back (<c>Change</c>).
/// The step that takes a series step back names the version that step made (<c>Etag</c>, when its answer came), the version before it (<c>Was</c>) and what it sent (<c>Forward</c>, <c>New</c>): what is there tells whether it arrived.
/// <c>Old</c>, of a split in a calendar of the app: the series that ends; its change is at Google before this new one is made.
/// </summary>
public sealed record GoogleWrite
{
    public const string Insert = "insert", Patch = "patch", Delete = "delete", Restore = "restore",
        Series = "series", SeriesDelete = "series-delete", SeriesRestore = "series-restore", Split = "split", Unsplit = "unsplit", Own = "own",
        Return = "return";          // a move between the app's calendars that was given up: the event stands in its old calendar again

    /// <summary>The steps that do not stand for the values of one entry: a read of the calendar never drops them, and no other change is merged onto them.</summary>
    public static readonly string[] Protected = [Series, SeriesDelete, SeriesRestore, Split, Unsplit, Return];

    public const string Person = "person", Ai = "ai";

    public string Kind { get; init; } = Patch;
    public string By { get; init; } = Person;
    /// <summary>Of a write that is the AI's (<c>By</c>): a change of the person waits in it too. Taken back the right, that change is still sent (<c>EntryStore.TakeBackAiAsync</c>).</summary>
    public bool Mine { get; init; }
    public string? Notify { get; init; }
    public string[] Fields { get; init; } = [];
    public string? Target { get; init; }
    public string? Etag { get; init; }
    public string? Was { get; init; }
    public JsonObject? Body { get; init; }
    public JsonObject? Forward { get; init; }
    public JsonObject? New { get; init; }
    public JsonObject? Back { get; init; }
    public string? NewId { get; init; }
    public string? NewEtag { get; init; }
    public Guid? Old { get; init; }
    public long? Change { get; init; }
    /// <summary>Of a move between the app's calendars that waits: the calendar and the event the entry really is at Google, where it goes back when the move is given up.</summary>
    public Calendar.Entries.Removal? Home { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static GoogleWrite? From(string? json) => json is null ? null : JsonSerializer.Deserialize<GoogleWrite>(json, JsonSerializerOptions.Web);

    /// <summary>
    /// Whose choice for the guests holds when two changes wait together: a choice belongs to the act it was given for. A delete, a restore or a step of a series is its own act. A change the guests would hear of (title, time, place,
    /// repeat) brings its own choice (none given: nothing is told, and a writer that finds guests asks); a change they would not hear of leaves the choice of the change that is still sent with it.
    /// </summary>
    private static string? Choice(GoogleWrite waiting, GoogleWrite next) =>
        next.Kind is Delete or Restore || Protected.Contains(next.Kind) || EventBody.Tells(next.Fields) ? next.Notify : waiting.Notify;

    /// <summary>
    /// What waits after <paramref name="next"/> comes on top of <paramref name="waiting"/> (one row per entry). No field and no step is lost. The latest actor decides who the row is (<c>By</c>): a person who acts on an entry after the AI
    /// changed it saw and confirmed the whole entry, so it is the person's; a change of the AI on top is held to the AI's rules (its switch, no guests). A series step is never merged: the caller refuses a second change while one waits.
    /// Whether the two cancel each other out so that nothing has to be sent is told by <see cref="Cancels"/>, and only of a row that was never begun.
    /// </summary>
    public static GoogleWrite Merge(GoogleWrite? waiting, GoogleWrite next)
    {
        if (waiting is null) return next;
        var kind = (waiting.Kind, next.Kind) switch
        {
            (Insert, Patch) => Insert,          // the insert takes the values the entry has when it is sent
            (Delete, Restore) => Restore,
            (Restore, Patch) => Restore,
            _ => next.Kind,
        };
        return next with
        {
            Kind = kind, Change = next.Change ?? waiting.Change,          // and By, of next: the latest actor
            Notify = Choice(waiting, next),
            Mine = next.By == Ai && (waiting.By == Person || waiting.Mine),
            Fields = [.. waiting.Fields.Union(next.Fields)],
        };
    }

    /// <summary>
    /// Whether <paramref name="next"/> takes back a waiting change that Google never heard of: an entry made and deleted before the first try. A delete and a restore never cancel out: an earlier delete may have been sent already (a
    /// delete, a restore and a delete that wait look like one delete), and the writer looks at what is there anyway.
    /// </summary>
    public static bool Cancels(GoogleWrite waiting, GoogleWrite next) => (waiting.Kind, next.Kind) is (Insert, Delete);
}
