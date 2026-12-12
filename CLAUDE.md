# calendar: working rules

An app of the owner's family: the plan of the day. It reads the family's calendars, turns what the owner wants to do and the tasks of every area of his life into realistic blocks, and writes them into a calendar of its own.

Built on the shared base of the app family. base version: **2.0.0-dev.71** (the copy in `base/`, synced with `sync-base.sh --pre` from the tag v2.0.0-dev.71; `base/COMMIT` names the commit; base releases 2.0.0 at the end). The copy is never edited here (CODE-07); the rulebook is [base/RULES.md](base/RULES.md). Our rules above come first and win where they differ.

**Before any work in this repository read `docs/WORKING-RULES.md` (the full rules and the map) and `docs/STATE.md`. Look rules up by number in `base/RULES-INDEX.md` when it exists, else `grep -n 'RULE-ID' base/RULES.md`; never read RULES.md, GUIDE.md or DECISIONS.md whole.**

- Nothing of the family's is changed: their calendars are read only; the app (and the AI) writes only into the calendar it created itself.
- Nothing private in the repository (SEC-06): no real name, address, domain, account, calendar name or event text, also not in tests and sample data.
- Never type a real password and never sign in to a real Google account; tests run against a stand-in.
- `base/` is a copy and is never edited here (CODE-07); changes go through the base repository and `scripts/sync-base.sh`.
- No new packages, no build step in the browser, no variables in the Compose file (CODE-02, CODE-06, OPS-02).
- Verify by running (TEST-02) and say what was not checked.
- Report to the owner in German, short; files in English.
- Releases, the GitHub repository and the deployment are the orchestrator's and need the owner's yes. No push.
