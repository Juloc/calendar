using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Web;
using Calendar.Ai;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Calendar.Tasks;

namespace Calendar.Services;

// The AI of this app (work package 5 of docs/migration-1.0.md): the sentence of a person becomes a proposal. The logic (the prompt, the strict reading of the answer, the checks of every value) is Logic/Ai/AiParse.cs, the one way data
// reaches a prompt is Logic/Ai/AiContext.cs (AI-01); this file only joins them.

/// <summary>A sentence of the person (at most 500 characters), the local day it is about ("2026-12-31") and the language of the answer ("de" or "en"; "en" when left out).</summary>
public sealed record ParseInput(string? Text, string? Day, string? Lang);

/// <summary>
/// Turns the person's sentence into a proposal: a new entry, a move of one of their own entries, a task, a routine, or a question back. It is a PREVIEW: nothing is made, changed or deleted; the answer holds the input of the normal service of that thing,
/// which the person confirms on the page (so every normal rule applies on top of the checks made here). The prompt holds the person's sentence and the data block of <see cref="AiContext"/> only; the answer is read strictly and every value is checked
/// like input from a stranger. Errors: <c>ai_off</c> (switch off or no hub key: nothing is asked and nothing counted), <c>ai_unavailable</c>, <c>ai_used_up</c>, <c>ai_limit</c>, <c>ai_failed</c> (not the strict shape), <c>ai_refused</c> (a value or label that may not be used).
/// Execute: it calls the hub through the base's client (PERF-01); the only thing it writes is the base's count of the AI calls.
/// </summary>
[NoTool("it is the AI's own use; the ai app calls add_entry (and the other tools) itself")]
public sealed class ParseWords(HubAi ai, AiContext context, PlanSettingsStore plan, EntryStore entries, TaskStore tasks, TimeProvider clock) : Service<ParseInput, ParsePreview>
{
    public override ServiceInfo Info => new(Op.Execute, "entries.write");

    protected override Error? Validate(ParseInput input) => Check(input).V.Error;

    private static (Validator V, string Text, string Lang, DateOnly Day) Check(ParseInput b)
    {
        var v = new Validator();
        var text = v.Text("text", b.Text, AiParse.MaxText);
        var lang = b.Lang is null ? "en" : v.OneOf("lang", b.Lang, ["de", "en"]);
        DateOnly day = default;
        if (!DateOnly.TryParseExact(b.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day) || day.Year is < 2000 or > 2100) v.Fail("day", b.Day is null ? Validator.Required : Validator.NotValid);
        return (v, text, lang, day);
    }

    protected override async ValueTask<Result<ParsePreview>> Run(Call<ParseInput> c)
    {
        var me = c.UserId;
        var (_, text, lang, day) = Check(c.In);
        if (!await ai.AvailableAsync(me, c.Ct)) return AiCodes.OffError();                       // switch off or no hub key: nothing is asked, nothing counted

        var s = await plan.GetAsync(me, c.Ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var from = DayPlanner.ToInstant(day, TimeOnly.MinValue, zone);
        var data = await context.BuildAsync(me, new AiRange(from, DayPlanner.ToInstant(day.AddDays(1), TimeOnly.MinValue, zone)), AiPurpose.Parse, c.Ct);
        var answer = await ai.AskAsync(me, "calendar.parse", AiParse.System(lang), AiParse.Prompt(text, data.Text), c.Ct, maxTokens: 600);   // counts first; the fixed codes of a failure pass on
        if (!answer.Ok) return answer.Error!;

        var env = new ParseEnv(data.Labels, zone, clock.GetUtcNow(), s.HorizonDays, await tasks.AreasAsync(me, c.Ct));
        return await AiParse.ReadAsync(answer.Value, env, async id => await entries.FindAsync(me, id, c.Ct), c.Ct);       // FindAsync names the person: somebody else's id finds nothing; nothing is written here, whatever the answer was
    }
}
