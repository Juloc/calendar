using System.Text.Json;
using System.Text.Json.Nodes;

namespace Calendar.Google;

/// <summary>
/// What waits in the outbox beside the entry itself (<c>outbox.google</c>): for a calendar of the person's own the app did not make, always; for a calendar of the app only when the guests are to be told or a series is split.
/// <c>Kind</c> says the step, <c>By</c> who asked (<c>person</c> or <c>ai</c>), <c>Notify</c> what the person chose for the guests (<c>all</c> or <c>none</c>; null: nothing was asked, nothing is sent), <c>Fields</c> what changed.
/// A series step names the master (<c>Target</c>), the version of it that was read (<c>Etag</c>), what is sent (<c>Body</c>), what a new event holds (<c>Insert</c>), what the rule was (<c>Back</c>) and the journal row that keeps the way back (<c>Change</c>).
/// </summary>
public sealed record GoogleWrite
{
    public const string Insert = "insert", Patch = "patch", Delete = "delete", Restore = "restore",
        Series = "series", SeriesDelete = "series-delete", SeriesRestore = "series-restore", Split = "split", Unsplit = "unsplit", Own = "own", SplitOwn = "split-own";

    /// <summary>The steps that do not stand for the values of one entry: a read of the calendar never drops them.</summary>
    public static readonly string[] Protected = [Restore, Series, SeriesDelete, SeriesRestore, Split, Unsplit, SplitOwn];

    public string Kind { get; init; } = Patch;
    public string By { get; init; } = "person";
    public string? Notify { get; init; }
    public string[] Fields { get; init; } = [];
    public string? Target { get; init; }
    public string? Etag { get; init; }
    public JsonObject? Body { get; init; }
    public JsonObject? New { get; init; }
    public JsonObject? Back { get; init; }
    public string? NewId { get; init; }
    public string? NewEtag { get; init; }
    public Guid? Old { get; init; }
    public long? Change { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static GoogleWrite? From(string? json) => json is null ? null : JsonSerializer.Deserialize<GoogleWrite>(json, JsonSerializerOptions.Web);

    /// <summary>What the guests are told when two changes wait together: once the person chose to tell them, they are told.</summary>
    public static string? Tell(string? earlier, string? later) => earlier == "all" || later == "all" ? "all" : later ?? earlier;

    /// <summary>
    /// What waits after <paramref name="next"/> comes on top of <paramref name="waiting"/> (one row per entry); null: nothing has to be sent. A series step is never merged: the caller refuses a second change while one waits.
    /// </summary>
    public static GoogleWrite? Merge(GoogleWrite? waiting, GoogleWrite next)
    {
        if (waiting is null) return next;
        var by = waiting.By == next.By ? next.By : "person";
        var notify = Tell(waiting.Notify, next.Notify);
        return (waiting.Kind, next.Kind) switch
        {
            (Insert, Patch) => waiting,                                                      // the insert takes the values the entry has when it is sent
            (_, Delete) => next with { Fields = [.. waiting.Fields.Union(next.Fields)] },     // the changed fields are kept: a restore before the send brings them back
            (Delete, Restore) => waiting.Fields.Length == 0 ? null : new GoogleWrite { Kind = Patch, By = by, Notify = next.Notify, Fields = waiting.Fields },
            (Patch, Patch) => next with { By = by, Notify = notify, Fields = [.. waiting.Fields.Union(next.Fields)] },
            (Restore, Patch) => waiting with { Notify = notify, Fields = [.. waiting.Fields.Union(next.Fields)] },
            _ => next,
        };
    }
}
