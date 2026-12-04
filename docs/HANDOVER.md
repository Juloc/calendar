# Hand-over (2026-12-04 evening, the move to the new PC)

Work on calendar 1.0 stopped here for the move. Read this first, then docs/BASE-MOVE.md, docs/DECISIONS.md (last two sections) and docs/STATE.md.

## Branches

- `migrate-1.0`: the main line of the move, on base 1.4.0. Every service is on base 1.x except Google (still in `src/Calendar/Old/`). The day and week pages are merged (3ea4018). The full suite before the pages: 297 of 319 pass, and the 22 that fail are the Google tests.
- `build/pages-plan`: one WIP commit (109aa17) on top of `migrate-1.0` with the Plan page (routines and settings), the routine pages, Changes and Run with undo, and PlanPageTests. **Never compiled, never tested, not looked at.**
- `build/pages-day-week`: already merged; it can be deleted.
- `dev`: behind; `migrate-1.0` goes into `dev` once it builds green.

## Next, in order

1. On `build/pages-plan`: compile, fix, then run PlanPageTests, PageTests and PageBudgetTests (the budget values for Plan are guesses). Look at the pages at 375 px and wide, light and dark. Update docs/STATE.md, then merge into `migrate-1.0`.
2. The pages that are left: settings with the calendar detail page, fixed dates, and the words sheet (the owner's sentence and the AI's suggestion side by side). Add the words field on the day page. The design is the mocks in ui-designer `designer/site/live/calendar/*.html`.
3. No tasks or import page: tasks come from todo through its plannable door (recommended to the owner, used until he answers).
4. Google last, against **base dev** (the outside-account part, base decision 367). There is no base 1.5; base releases 2.0.0 at the end.
5. Swap the four kit stopgaps (marked "STOPGAP until base fixes") when base dev has the fixes.
6. Run the release image on an empty database, then the full check. Release 1.0 only with the owner's own yes.

## Waiting for the owner (JulOS chief's big round)

- Tasks from todo (recommended) or calendar's own inbox.
- At the 1.0 deploy: stop the old 0.2.0 stack and keep its volumes (recommended).
