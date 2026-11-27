# Milestone 4: tasks from every area (plan, nothing built yet)

Status: **draft for the orchestrator's read-through, 2026-11-25.** Builds on [ARCHITECTURE.md](ARCHITECTURE.md) sections 1.3, 1.8, 4 and 7 and on what milestones 1 to 3 built. Scope line from [SCOPE.md](SCOPE.md): *a small inbox of tasks with a duration, an area and, if there is one, a date it is due; the owner's Google Tasks can be read in once (read only) and are sorted into areas with the AI's help, he confirms the sorting; tasks are planned into blocks like routines; other apps deliver tasks and dates through one small interface.*

Done when (for the owner): **I put things into one inbox, each with a size, an area and maybe a due date; the planner gives the next steps a place in the free time, and what does not fit is listed; my old Google Tasks are read in once and sorted into areas with a proposal I confirm; `notes` can send exams and hand-in dates.** Nothing of this writes to Google Tasks, ever.

## 1. What a task is here

A task is **a piece of work with a size, not a time**: "call the tax office, 20 minutes, due Friday", "sort the cellar, 3 hours in pieces of 45 minutes". The planner turns open tasks into **blocks** in the free time (kind `task`), exactly as it does for routines: same buffers, same daily limit, same stable names, same "never moves what the person placed", same undo. A task with a due date is laid **before** it; a task without one is laid only where there is room left.

Areas are the owner's own words ("Health", "House", "Smart home"); they are a label and a colour, nothing else (the planner does not treat areas differently in 1.0; an area can carry a weekly limit later, see IDEAS).

## 2. Data (migrations `006_tasks.sql`, `007_task_import.sql`, `008_apps.sql`)

```sql
create table area (
  id      uuid primary key,
  user_id uuid not null references users (id) on delete cascade,
  name    text not null,                           -- 1 to 50 characters
  hue     int  not null default 200 check (hue between 0 and 359),   -- a colour in the app's palette, set by hue only (COLOR-01)
  unique (user_id, lower(name))
);                                                    -- at most 20 per person (checked in code)

create table task (
  id               uuid primary key,
  user_id          uuid not null references users (id) on delete cascade,
  area_id          uuid references area (id) on delete set null,
  title            text not null,                  -- 1 to 200
  note             text not null default '',       -- 4000; never sent to Google, never to the AI unless the person asks for it on that task
  minutes          int  not null default 30 check (minutes between 5 and 600),
  min_part_minutes int  not null default 30 check (min_part_minutes between 5 and 240),
  splittable       boolean not null default false,
  due_on           date,
  not_before       date,
  priority         int  not null default 2 check (priority between 1 and 3),
  state            text not null default 'open' check (state in ('open', 'done', 'dropped')),
  source           text not null default 'hand' check (source in ('hand', 'google_tasks', 'app')),
  source_app       text, source_ref text,           -- the other app and its id for the task (idempotent delivery)
  minutes_done     int  not null default 0,          -- of a splittable task: what is already done
  skip_count       int  not null default 0,
  done_at          timestamptz,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  constraint part_fits check (min_part_minutes <= minutes)
);
create unique index task_source on task (user_id, source_app, source_ref) where source_app is not null;
create index task_open on task (user_id, due_on) where state = 'open';

alter table entry add column task_id uuid references task (id) on delete set null;   -- blocks of a task: origin 'routine' is not reused, see 3
-- entry.origin gets the value 'task'; entry.kind gets 'task'
```

Import of Google Tasks (once, read only), and the sorting proposal:

```sql
-- One row per imported Google task, so a second import does not make doubles and nothing is lost if the person confirms later.
create table task_import (
  id          uuid primary key,
  user_id     uuid not null references users (id) on delete cascade,
  google_list text not null,                        -- the id of the list at Google (opaque)
  google_task text not null,                        -- the id of the task at Google
  list_title  text not null,                        -- the name of the list: a hint for the sorting, shown only to its person
  title       text not null, note text not null default '', due_on date,
  completed   boolean not null default false,
  state       text not null default 'new' check (state in ('new', 'proposed', 'accepted', 'skipped')),
  task_id     uuid references task (id) on delete set null,   -- the task made from it, when accepted
  imported_at timestamptz not null default now(),
  unique (user_id, google_list, google_task)
);

-- What the AI (or the plain rules) proposes for an imported task; the person confirms, changes or refuses each. Nothing becomes a task before that.
create table task_proposal (
  import_id  uuid primary key references task_import (id) on delete cascade,
  user_id    uuid not null references users (id) on delete cascade,
  area_name  text,                                  -- an existing area, or a new name the person may accept
  minutes    int check (minutes between 5 and 600),
  due_on     date, priority int check (priority between 1 and 3),
  made_by    text not null check (made_by in ('ai', 'rules')),
  reason     text not null default '',              -- one short line, shown to the person
  created_at timestamptz not null default now()
);
```

Keys for the small interface of other apps (see 5): the `app_key` table of ARCHITECTURE.md 1.8, with the correction below.

```sql
create table app_key (
  id           uuid primary key,
  user_id      uuid not null references users (id) on delete cascade,
  app          text not null,                       -- slug of the other app, 'notes'
  key_hash     text not null unique,                -- SHA-256 of a 256-bit key, shown once
  can          text[] not null default '{task,date}',
  area_id      uuid references area (id) on delete set null,   -- default area of what it sends
  enabled      boolean not null default true,
  last_used_at timestamptz,
  created_at   timestamptz not null default now(),
  unique (user_id, app)
);
```
(ARCHITECTURE.md 1.8 had `app` unique alone; one person's key per app is right.) Dates delivered by apps (exams, hand-in dates) are rows of `entry` with origin `fixed`, a fixed source of kind `app` per (person, app) in `fixed_source` (migration 008 extends its kind check); they are read only and never written to Google, like milestone 2.

## 3. How tasks become blocks

The planner (`Planner/DayPlanner.cs`) stays pure and gets one more input list and one more pass, after the routines (routines win the free time; tasks take what is left):

```
TaskSpec(Id, Title, MinutesLeft, MinPart, Splittable, DueOn?, NotBefore?, Priority, SkipCount)
```
Rules, in order (all tested like the routine rules):
1. Tasks are sorted by `(DueOn asc with none last, Priority, SkipCount desc, created order, Id)`; the order is fixed by explicit tie-breakers (same input, same output).
2. A task is laid on the earliest day on or after `max(today, NotBefore)` that has a gap of its size (or of one part, if splittable) inside the person's day window, with the buffers around dates and the daily limit. A due date means the last block must **end by the end of the day before the due date** when possible; otherwise it may take the due day itself; otherwise it is `Unplaced('due_before_room')`.
3. A task without a due date is laid only into days that stay **under 80 percent of the daily limit** (due work keeps its room).
4. A splittable task is cut into parts of at least `MinPart`; the parts are spread (not two parts of one task on one day unless nothing else fits); `MinutesDone` is subtracted.
5. Blocks carry stable names `taskId|date|n`; kept where they still fit; moved only when a new date hits them; reasons as for routines. A task skipped five times is suggested for dropping (a note on the task, never done by itself).
6. A block marked done adds its minutes to `minutes_done`; when all minutes are done the task is done. A block skipped adds `skip_count`. A task marked done or dropped removes its future blocks (as a run that can be taken back). Editing the size or the due date marks the plan dirty (the quiet minute of milestone 3).
7. Unplaced reasons for tasks: `no_free_window`, `no_gap_long_enough`, `daily_limit`, `due_before_room` ("this does not fit before Friday"). They are listed on the Plan page next to the routines'.

Blocks use `entry.origin = 'task'`, `kind = 'task'`, `task_id`; they go into the own Google calendar only through the one write path, with the task's **title only** (never the note, never the area name: ARCHITECTURE.md 11, point 8). Moving a block pins it, like a routine block.

## 4. Pages and endpoints (every statement names the owner; every list is paged by cursor, LIST-01)

Pages (phone first, parts of the base's kit): **Tasks** (the inbox: a quick-add line with title, minutes and due date; the list with area chips and a filter "due soon / no date / area"; a task opens in a sheet with size, area, due date, priority, splittable, note; done / drop), **Areas** (inside Settings: names and colours), **Read in Google Tasks** (a step-by-step page inside Tasks, see 6), **Access for other apps** (Settings: a key per app, shown once, with the list of what that app sent last), and on the **Plan** page the tasks' "did not fit" lines. In the day and week view a task block has its own colour (the area's hue as a small mark, the kind colour stays the base's token).

| Method and path | Does |
|---|---|
| `GET /api/areas`, `POST`, `PUT /api/areas/{id}`, `DELETE` | areas (delete leaves tasks without an area) |
| `GET /api/tasks?state=&area=&due=&cursor=&limit=` | the inbox, paged |
| `POST /api/tasks`, `GET/PUT/DELETE /api/tasks/{id}` | create, read, change, delete a task of the person |
| `POST /api/tasks/{id}/state` | `done` / `open` / `dropped`; marking a block done goes through `POST /api/entries/{id}/state` (milestone 3) |
| `GET /api/tasks/import/state` | `{ available, status, counts }` of the one-time read-in |
| `POST /api/tasks/import/start` | begins the Google Tasks consent (see 6) |
| `POST /api/tasks/import/finish` | reads the lists (after the consent), makes `task_import` rows |
| `GET /api/tasks/import?state=&cursor=` | the imported tasks with their proposals |
| `POST /api/tasks/import/propose` | asks for proposals: AI if there is a hub, else rules (see 7); rate limited |
| `POST /api/tasks/import/{id}/accept` | makes a task from the import row with the (possibly edited) values |
| `POST /api/tasks/import/{id}/skip` | leaves it out |
| `POST /api/tasks/import/accept-all` | accepts every proposal the person has seen, as one step |
| `GET/POST/DELETE /api/app-keys` | the keys for other apps of this person |

Input is checked by `Validator`; errors have codes with German and English texts (I18N-02). Limits: 20 areas, 2000 open tasks per person, 500 imported rows per import.

## 5. The small interface for other apps (a door, SEC-07)

Exactly as ARCHITECTURE.md section 7, with these details settled:

- A door `new ApiDoor("/api/v1", CheckAppKey, maxBodyBytes: 64 << 10)`; keys `ck_<id>.<secret>`; only the SHA-256 is stored; constant-time compare; 120 requests a minute per key, wrong keys 10 a minute per address; the person and the app come **from the key**, never from the body.
- `PUT /api/v1/tasks/{ref}` creates or updates (idempotent through `unique (user_id, source_app, source_ref)`): `{ title, minutes?, dueOn?, notBefore?, areaName?, note? }`. `areaName` must match an existing area of that person (case-insensitive), else the key's default area, else none: **an app cannot create areas**.
- `DELETE /api/v1/tasks/{ref}` marks the task `dropped` (only a task of that app; nothing the person made).
- `GET /api/v1/tasks/{ref}` answers `{ state, plannedAt? }` so `notes` can show "planned for Tuesday".
- `PUT /api/v1/dates/{ref}` and `DELETE`: a fixed date `{ title, start, end?, allDay? }` shown in the views, read only, never written to Google, in the person's fixed source of kind `app`.
- **What an app can never do:** read anything of the plan, the calendars, other tasks, the other person, Google, tokens or the AI; write into Google; touch a task or date of another app or of the person; set `pinned`, area, origin or calendar; create areas or keys; send more than 200 changes an hour or hold more than 500 open tasks; send HTML, a title over 200 or a note over 4000 characters (plain text, validated).
- Every call is audited as a count per app and day (no content); an app that sends wrong values can at most fill its own tasks, which the person sees under the app's name and can delete in one tap (`DELETE /api/app-keys/{id}?withData=true`).
- A key is bound to **one person** (the one who created it). The second person's `notes` uses their own key.
- Until an app exists, nothing calls this door; it works with a stand-in app in the tests.

## 6. Google Tasks: read once, never write

**Scope:** `https://www.googleapis.com/auth/tasks.readonly` ("View your tasks" in Google's wording; sensitive, **to be confirmed on the consent screen and in Google's scope list**; the pages were not read for this plan). Calls (all `GET`): `tasks.tasklists.list` and `tasks.tasks.list` per list (`showCompleted`, `showHidden`, `maxResults=100`, paged by `pageToken`). The fields used: `id`, `title`, `notes`, `status` (`needsAction` / `completed`), `due` (a date, the time part is ignored by Google), `parent`. **Unconfirmed until read in Google's reference:** exact field names and the page size limit.

**How the scope is asked for.** The three scopes of milestone 1 stay as they are; the tasks scope is **not** part of the first connection. The page "Read in Google Tasks" starts a second, separate consent with `include_granted_scopes=true` and `scope=tasks.readonly`; the token that comes back replaces the stored one (a token with four scopes). The scope check of `GoogleScopes.Compare` gains one **optional** scope (`TasksRead`): missing is allowed, extra beyond the four is still refused and revoked. Nothing else about the connection changes.

**Once.** The import reads all lists, writes `task_import` rows (idempotent on the Google ids), and ends. After it the page offers **"Remove the Google Tasks permission"**: a disconnect plus a new connect with the first three scopes only (the only way to narrow a token), keeping all local data (the kept own calendar is taken back by the rule of milestone 1). A second read-in is possible later and shows only what is new. Completed tasks are not imported by default (a tick "also the finished ones" exists). The notes of Google tasks are stored in `task_import` for the sorting and shown to their person only.

**Read only, always:** no `tasks.insert/patch/delete/move`; the client has no method that sends anything but a `GET` for Tasks (a source scan test like the one for events, and the stand-in refuses every write to Tasks with 403).

## 7. Sorting: the AI only proposes, the owner confirms; what works without the hub

The sorting has two sources of a proposal and **one path to a task**: nothing becomes a task before the person accepts it (one by one, or "accept all I have seen").

- **Without the hub (always works):** the rules. Per imported task: the area whose name appears in the task's title or note, or in the name of its Google list ("House" list → area "House"), else none; minutes from words ("30 min", "2 h" in the title), else a default by the length of the title (30); due date from Google; priority 2. A task with no area stays in "No area" for the person to assign by hand (a bulk "give these 12 the area ..." exists). Made by `rules`.
- **With the hub (`ai` scope, the person has switched the AI on):** one gateway call per batch of at most 30 imported tasks (`docs/AI-GATEWAY.md` of JulOS: `POST /api/ai/v1/chat`, `stream:false`, `maxTokens` ≤ 2000, `effort: "low"`). **Given:** the person's area names, and for each task a number, the title, the list's name and the due date; the note only if the person ticked "let the AI read the notes". **Never:** calendars, events, other people, names of the family, the other tasks outside the batch, tokens, Google ids. Titles are untrusted text and enter the prompt inside a data block with the instruction that the block is data; the answer is **JSON only** (`[{n, area, minutes, due?, priority?, reason}]`), parsed by a fixed schema; an unknown area name becomes "new area, proposed", never created by itself; numbers are resolved to the person's own rows (the AI cannot name an id). Made by `ai`, with its one-line reason shown.
- Counts toward the daily AI limit per person (milestone 5 builds the limit; here the same counter `ai_usage` is created early); a budget or provider error answers "AI is not available now" and offers the rules instead. **The AI never writes a task, an area, a plan or anything in Google in this milestone.**
- The hub is not needed for anything else of milestone 4. Tests use the gateway's fake provider and a local stand-in for it.

## 8. Tests and checking by running

Tests: the **planner rules for tasks** as pure tests (due date and the day before, no date and the 80 percent rule, splittable parts, daily limit shared with routines, unplaced reasons, stable names and no churn, order independence, DST day, speed with 200 tasks); **who sees what** for every new endpoint with two people (tasks, areas, imports, proposals, keys, blocks); the **door** (wrong key, key of another person, rate limit, size limit, idempotent `PUT`, an app cannot touch another app's task or create an area, cannot read the plan); the **Google Tasks client** against the stand-in (read once, idempotent re-import, a write is impossible, scope check with the optional scope, token replaced and narrowed again); the **sorting** (rules without a hub; the AI path against the fake provider: data block, JSON schema, unknown area is only proposed, nothing becomes a task before accept; what the prompt contains and does not contain, searched in the sent text); migrations apply in order. Checked by running (container, stand-in for Google, Tasks and the gateway): inbox on the phone, a plan with tasks, the read-in and the proposals page, a stand-in app delivering tasks and dates. **Only the owner can check:** the real consent screen with the tasks scope, the real field names of Google Tasks, the real gateway.

## 9. Slices, in order (each runnable, tested, committed)

4a areas and tasks (data, endpoints, inbox page, no planning); 4b the planner for tasks and the blocks (pure planner first, then the service); 4c the door for other apps and the keys page; 4d Google Tasks read-in (client, stand-in, import, narrowing); 4e the sorting (rules, then the hub path against the fake provider) and the proposals page; then a message and the review.

## 10. Open points for the orchestrator, each with my proposal

1. **Tasks scope on the same token or a separate one?** Proposal: the same token, added by a second consent, narrowed again by "remove the permission" (disconnect plus connect). Alternative: a second Google connection with only the tasks scope; more tables, a second token to protect; I would not.
2. **Optional scope in `GoogleScopes.Compare`.** Proposal: yes, one optional scope; anything else extra stays refused.
3. **Size of a task when nothing is known.** Proposal: 30 minutes by default, the proposal page shows it and the owner changes it; an hour-less task cannot be planned, so the field is never empty.
4. **Do tasks go before routines or after?** Proposal: after (routines win, tasks take what is left); a task with a due date that does not fit is reported with "make room" and the owner may raise its priority or shorten a routine himself. Alternative: tasks due within 2 days may take a routine's place; I would leave that out of 1.0.
5. **Area limits and the weekly balance** ("not more than 3 hours of renovation a week") are tempting; proposal: not in 4, an entry in IDEAS.md.
6. **A second import** shows only new tasks; proposal as written. Should the owner be able to import completed tasks? Proposal: off by default, one tick.
7. **Notes to the AI.** Proposal: off by default, one tick per sorting run, stated plainly on the page ("the notes of these tasks are sent to the AI").
8. **Keys of other apps per person.** Proposal: as written (one key per app and person, shown once); the owner makes the key in Settings and pastes it into the other app. Nothing automatic through the hub in 4.
9. **`ai_usage` early.** Proposal: create the table and the counter in 4e (the daily limit and the plan's use come in 5); default 20 calls a day.
10. **What the planner does with the other person's tasks.** Proposal: nothing: tasks are private to their person in 1.0 (no sharing, no shared tasks); only dates and busy intervals are shared, as in milestone 1.
