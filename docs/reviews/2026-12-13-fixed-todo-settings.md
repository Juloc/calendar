# Verified: fixed dates, birthdays, To-Do link, settings

### F1 The AI can read birthday names and birth years through a tool — REFUTED
- `[Tool]` on ReadFixedBirthdays is a recorded choice: docs/migration-1.0.md:1018 ("Marks: `[Tool]` read_fixed_birthdays only") and :1028; BASE-MOVE.md:130 "Read tools are `[Tool]`".
- docs/DECISIONS.md:92 ("Birthdays are sent as 'Birthday'") sits under "Milestone 5, slice 5b (the context and the gateway client)" and covers AiContext (Logic/Ai/AiContext.cs:23,61), the calendar's own prompt to the hub. It says nothing about the tool door, where the person's own AI reads the person's own data through a connection with the `tools` scope that the person grants.
- The tool door already shows the names anyway: ReadEntries is `[Tool]` (Service/Entries/EntryServices.cs:32) and returns birthday entries, whose title is the name plus age (Logic/Fixed/FixedService.cs:74, IcsParser.BirthdayOccurrences title = `Clean(name) + " (age)"`). So marking only this one service NoTool would not do what the finding says.
- There is no per-person or per-setting gate. If the owner wants names kept from the tool door, that is a new decision covering ReadEntries too, not a fix to this file.

### F2 Unsupported RRULE parts are silently ignored, so wrong dates are shown — CONFIRMED
- Logic/Fixed/IcsParser.cs:116 refuses only BYSETPOS and unknown FREQ. Candidates (:276) returns `first + k*interval` for DAILY and ignores `days`/`months`. WEEKLY (:277-282) ignores `months`. MONTHLY (:283) never gets `months`. MonthCandidates (:325-339) uses BYDAY *instead of* BYMONTHDAY (`else if`).
- RFC 5545 3.3.10: BYDAY and BYMONTH *limit* for DAILY, and BYMONTH limits for WEEKLY and MONTHLY. With MONTHLY, BYDAY limits when BYMONTHDAY is present, so the two intersect. So `FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR` gives weekends, and `FREQ=MONTHLY;BYDAY=FR;BYMONTHDAY=13` gives every Friday. BYYEARDAY, BYWEEKNO and BYHOUR/BYMINUTE/BYSECOND are dropped silently.
- This is reachable: any subscribed feed goes through IcsParser.Parse (FixedService.ExpandAsync, :28). The own-entry path (Recurrence.Check) refuses DAILY;BYDAY (tests/Calendar.Tests/RecurrenceTests.cs:109), but feeds are not filtered that way. No test covers these rules for feeds.
- Fix (Logic/Fixed/IcsParser.cs, tests/Calendar.Tests/FixedPureTests.cs): in Candidates, filter DAILY by `days` (only ordinal 0) and `months`. Filter WEEKLY and MONTHLY by `months`. In MonthCandidates, when both BYDAY and BYMONTHDAY are given, take the intersection. In ToEvent, refuse (return null, as for BYSETPOS) BYYEARDAY, BYWEEKNO, BYHOUR, BYMINUTE and BYSECOND, and also an ordinal BYDAY with DAILY or WEEKLY. Add one test per case.

### F3 EXDATE and RECURRENCE-ID only match when written in the same zone form as DTSTART — CONFIRMED
- IcsParser.cs:121 and :123 keep `ParseTime(...).Local`. For a `Z` value that is the UTC wall time (:132). For TZID it is the zone's wall time. Expand compares that with the candidate wall time in `ev.Zone` (:180, `skip.Contains(start)`). The overridden and cancelled sets (:165-166, :96) are built the same way.
- RFC 5545 3.8.5.1 allows EXDATE as a UTC DATE-TIME while DTSTART has a TZID, and it is the same instant. So `DTSTART;TZID=Europe/Berlin:...T080000` with `EXDATE:...T070000Z` does not match, and the excluded instance is still shown. The tests use the same form on both sides only (FixedPureTests.cs:112-113, both `Z`).
- Fix (Logic/Fixed/IcsParser.cs + tests): store EXDATE and RECURRENCE-ID as instants: `ToInstant(local, zone)` with their own parsed zone, or for date-only values as the date. In Expand, compare `ToInstant(start, ev.Zone)` (already computed as `a`) against the instant set, and compare the date for date-only values. IcsEvent.ExDates/RecurrenceId change type accordingly. Add a test with a TZID DTSTART and a UTC EXDATE/RECURRENCE-ID.

### F4 Reading To-Do's answer body has no time limit — CONFIRMED (ReadAsync only)
- Integrations/Todo/TodoClient.cs:10 sets only `HttpClient.Timeout`. :40 uses `ResponseHeadersRead`, so that timeout ends when the headers arrive. The body loop at :46-52 runs on `ct` alone. From TodoSyncWorker.cs:21/:39 that is the host's stop token. A stalled body blocks the worker loop (:19-25) until the app restarts.
- SendTaskAsync (:58-83) reads no body, and its SendAsync is covered by HttpClient.Timeout. That part of the finding does not apply.
- Fix (Integrations/Todo/TodoClient.cs): in ReadAsync, create a linked CTS with `CancelAfter(20 s)` that covers SendAsync and the body read. Map its cancellation (when `ct` is not cancelled) to `TodoFailure.Unreachable`. Optional: one shared bounded-read helper with FeedFetcher.cs:116-127.

### F5 Adding or changing a link parses the feed twice — CONFIRMED
- FixedService.cs:37 (CheckAsync → ExpandAsync, the result is thrown away) and :50 (RefreshAsync → ExpandAsync on the same text). Callers: FixedServices.cs:39 then :42 (AddFixedSource), and :65 then :69 (UpdateFixedSource).
- The result is correct; only the cost is doubled (each ExpandAsync has its own 5 s budget, :26).
- Fix (Logic/Fixed/FixedService.cs, Service/Fixed/FixedServices.cs): CheckAsync returns the expanded occurrences. RefreshAsync takes optional occurrences in place of `text` and skips the fetch and the expansion when they are given.

### F6 UpdateFixedSource and UpdateFixedBirthday are reached only by tests — CONFIRMED
- The only references outside their declarations (FixedServices.cs:50, :132) are tests/Calendar.Tests/FixedTests.cs:88, :220, :229, :287. No page uses them, and Pages/Settings/FixedPages.cs:41 says "a birthday is changed by removing and adding it again".
- They are not exposed generically: base maps JSON doors only for `[ServiceEndpoint]` services (base/src/Base.Web/ServiceEndpoints.cs, BaseApp.cs:373), and neither carries one. Both are `[NoTool]`, so they are not on the tool door.
- Fix: remove both services, their input records (UpdateSourceInput, UpdateBirthdayInput, FixedRules.SourceChange if then unused, FixedStore.UpdateBirthdayAsync and UpdateAsync if then unused) and the tests at FixedTests.cs:88, :220, :229, :287. Or, if the owner wants changing, add the edit pages on the Fixed page. That is a product choice, so ask.

Counts: 5 CONFIRMED (F2, F3, F4, F5, F6), 1 REFUTED (F1), 0 UNSURE.
