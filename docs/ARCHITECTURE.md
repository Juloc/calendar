# Architecture (read by the orchestrator 2026-11-25; the decisions of section 11 are worked in)

Scope: [SCOPE.md](SCOPE.md). No code yet. All names, calendars and events below are made up (`example.com`, "Anna", "Ben").
Words: **the own calendar** = the calendar this app creates at Google for one person. **Read calendars** = the calendars a person chose for the app to read. **Entry** = one block or date in the app. **Block** = an entry the planner made.

## 0. Shape and the choices that carry the rest

One container plus PostgreSQL, on the base (`users`, sessions, `SecretBox`, settings, doors, `BackgroundService` as the base's own purge worker shows). Plain SQL, numbered migrations, no new package (CODE-02): the Google client is `HttpClient` + `System.Text.Json`; the planner is plain C# with no I/O.

Parts (folders of the app project):

| Part | Does | Touches |
|---|---|---|
| `Logic/Plans/` (DayPlanner, DayOverview, PlanHints) | pure functions: input records in, blocks and "did not fit" out | nothing (no DB, no clock, no network) |
| `Google/` | OAuth flow, token store, Calendar REST client, sync worker, write queue | Google, tables `google_*`, `entry`, `outbox` |
| `Plans/` | runs a plan (loads input, calls planner, writes blocks and `plan_change` rows in one transaction), undoes a run | DB |
| `Ai/` | prompts, redaction by visibility, hub gateway client, daily counter | hub, DB |
| `Api/` | session endpoints for the pages; one **door** `/api/v1` for other apps | DB |

Four decisions (all decided, section 11):

1. **The app's tables are the truth for what the app plans; Google is the truth for what the person did there** (section 3). The own calendar is a mirror we write to, and an input we read back.
2. **Planning is deterministic and has no AI inside.** The AI proposes entries and moves; the same planner and the same write path apply them (section 5).
3. **Times are stored as UTC `timestamptz` plus the person's IANA zone**; "a walk at 12:30" is a rule in the person's zone, so a change of summer time does not move it.
4. **Polling, not push channels, in 1.0** (section 3.4).

## 1. Data (plain SQL, numbered migrations)

People come from the base (`users.id uuid`, roles `admin`/`member`; the owner is `admin`, the second person `member`). Every table below with a `user_id` is read and changed only together with it (DATA-03). Shown as the migration files they will become; each is one `NNN_name.sql`.

### 1.1 `010_google.sql`: the connection, the calendars, what the AI may see

> **Changed in 1.0 (migration `012_google_outside.sql`, base 1.4 outside account).** The connection is no longer the app's: the sign-in, the tokens (sealed by the base), the refresh, the revoke, the client id and secret and the account label are the base's `outside_accounts`, `outside_clients`, `outside_flows` and `outside_revoke_queue` (`OutsideConnect`, `OutsideTokens`, `OutsideStore`; provider `OutsideProviders.Google` with the three scopes in `Integrations/Google/GoogleProvider.cs`, and a hook that reads the account label from the primary calendar). The tables `google_client`, `google_connection`, `google_oauth_flow` and `google_revoke_queue` below are dropped; what stays of the connection is `google_state` (`user_id`, `calendars_synced_at`, `active_until`, `kept_own_calendar_id`). The connection a page shows is `outside_accounts` joined with `google_state` (`GoogleStore.GetConnectionAsync`). The rest of this section (calendars, entries, outbox) is as written.
>
> How the app uses it: `GoogleAccess.RunAsync` takes the access token only from `OutsideTokens.AccessTokenAsync(person, "google")`; on a 401 it calls `RejectedAsync` and retries once if the base says so; a person who needs to connect again stops the sync for that person only (the worker plans her again in 5 minutes). The connect ends in the service `FinishGoogle` (finish under the person's own session, then read the calendar list and make or find the own calendar), the disconnect is `DisconnectGoogle` (forget what was read, then the base's disconnect, which revokes). Folders by layer (SVC-01): `Data/Google`, `Logic/Google`, `Service/Google`, `Integrations/Google` (the Calendar API calls over `HttpClient`), `Workers` (`GoogleSyncWorker`, `GoogleSync`).
> Tests: the base's stand-in is the Google sign-in (`BASE_OUTSIDE_STANDIN`), the app's `GoogleStandIn` answers only the Calendar API (`CALENDAR_GOOGLE_STANDIN`), see DECISIONS.md.

```sql
-- The one Google client of the installation (decided 2026-11-25): entered once by the admin in the installation settings, see 2.4.
-- The secret is encrypted with SecretBox (owner id = a fixed constant), is write-only and is never returned by any endpoint.
create table google_client (
  id                smallint primary key check (id = 1),
  client_id         text not null,
  client_secret_enc text not null,
  updated_at        timestamptz not null default now()
);

-- One Google connection per person; each person connects her or his own Google account through the one client above.
create table google_connection (
  user_id           uuid primary key references users(id) on delete cascade,
  google_sub        text,                      -- Google's stable account id, from the id token; shown as the account's mail address only to its own person
  account_label     text,                      -- e.g. "anna@example.com", for the settings page only
  refresh_token_enc text,                      -- null = not connected / token lost
  access_token_enc  text,
  access_expires_at timestamptz,
  scopes            text not null default '',  -- space separated, what Google really granted (checked against section 2.1 after consent)
  status            text not null default 'new'
                    check (status in ('new','connected','needs_reconnect','revoked')),
  status_reason     text,                      -- fixed code, never Google's text (e.g. 'invalid_grant', 'scope_missing')
  connected_at      timestamptz,
  last_ok_at        timestamptz,
  created_at        timestamptz not null default now()
);

-- Short-lived OAuth start records (state is bound to the browser by a cookie as in AUTH-13).
create table google_oauth_flow (
  state_hash   text primary key,               -- SHA-256 of state
  user_id      uuid not null references users(id) on delete cascade,
  verifier_enc text,                           -- PKCE verifier if used (2.3)
  created_at   timestamptz not null default now()   -- valid 10 minutes, purged by the worker
);

-- The calendars of the person's Google account (from calendarList.list), whether chosen, and what the AI may see.
create table google_calendar (
  id                uuid primary key,
  user_id           uuid not null references users(id) on delete cascade,
  google_id         text not null,             -- calendar id at Google
  summary           text not null,             -- name as Google shows it (private, never logged)
  access_role       text not null,             -- freeBusyReader | reader | writer | owner | none
  is_own            boolean not null default false,   -- the one calendar this app created
  chosen            boolean not null default false,   -- read it? (always true for the own calendar)
  ai_visibility     text not null default 'none' check (ai_visibility in ('all','busy','none')),
  shared_with_family boolean not null default false,  -- the other person's plan may use it, see 1.7
  family_visibility text not null default 'busy' check (family_visibility in ('all','busy','none')),
  sync_token        text,                      -- events.list nextSyncToken
  synced_at         timestamptz,
  sync_state        text not null default 'idle' check (sync_state in ('idle','needs_full','error')),
  hidden_at         timestamptz,               -- gone from Google's list
  unique (user_id, google_id)
);
-- Exactly one own calendar per person:
create unique index google_calendar_one_own on google_calendar(user_id) where is_own;
-- The AI may never be given a calendar the person did not open to it, and the own calendar is the app's:
alter table google_calendar add constraint own_is_chosen check (not is_own or chosen);
```

### 1.2 `011_entries.sql`: entries and where each came from

One table for everything shown on the day and week view and used as planner input. Read-calendar events are stored too (a cache, so the pages and the planner work when Google is away) but flagged `readonly`.

```sql
create table entry (
  id             uuid primary key,
  user_id        uuid not null references users(id) on delete cascade,
  calendar_id    uuid references google_calendar(id) on delete cascade, -- the calendar it lives in (own or read); null = only in the app (fixed date of 1.6, local)
  google_event_id text,                         -- event id at Google; null until written
  google_etag    text,                          -- etag we last saw/wrote
  google_updated timestamptz,                   -- 'updated' we last saw
  origin         text not null check (origin in ('hand','routine','task','ai','app','google','fixed')),
    -- hand: typed or dragged by the person here; routine/task: laid by the planner; ai: made by the AI; app: delivered by another app (1.8);
    -- google: an event of a read calendar, or an event the person made in the own calendar at Google; fixed: a fixed date of 1.6
  kind           text not null default 'event' check (kind in ('event','routine','task','buffer','birthday','holiday','other')),
  title          text not null,
  note           text,
  starts_at      timestamptz not null,
  ends_at        timestamptz not null check (ends_at > starts_at),
  all_day        boolean not null default false,
  zone           text not null,                  -- IANA zone of the person at creation
  busy           boolean not null default true,  -- opaque vs transparent at Google
  pinned         boolean not null default false, -- true = the planner never moves it (every 'hand' entry; a Google edit of a block pins it)
  readonly       boolean not null default false, -- true = lives in a read calendar: never written
  state          text not null default 'planned' check (state in ('planned','done','skipped','cancelled')),
  routine_id     uuid,                           -- fk added below (table comes in 1.4)
  task_id        uuid,
  plan_run_id    uuid,                           -- the run that created/last moved it (null if by hand)
  source_app     text, source_ref text,          -- 'notes' + the other app's id for it (1.8); unique with user_id
  deleted_at     timestamptz,                    -- soft delete: gone at Google or removed here; purged after 30 days
  created_at     timestamptz not null default now(),
  updated_at     timestamptz not null default now(),
  constraint readonly_has_no_write_origin check (not readonly or origin in ('google','fixed'))
);
create index entry_user_time on entry(user_id, starts_at) where deleted_at is null;
create unique index entry_google on entry(calendar_id, google_event_id) where google_event_id is not null;
create unique index entry_source on entry(user_id, source_app, source_ref) where source_app is not null;

-- Writes to Google wait here until sent (3.2). One row per wanted change, in order per calendar.
create table outbox (
  id          bigserial primary key,
  user_id     uuid not null references users(id) on delete cascade,
  entry_id    uuid not null references entry(id) on delete cascade,
  op          text not null check (op in ('insert','update','delete')),
  attempts    int not null default 0,
  next_try_at timestamptz not null default now(),
  last_error  text,                              -- fixed code only
  created_at  timestamptz not null default now()
);
```

> **Changed in fix round 1 (2026-12-06, migration `013_outbox_version.sql`).** The table as built has one row per entry (merged, `entry_id` is the key) and a `version` from the sequence `outbox_version`: every change merged into the row takes a new number, and the worker's acknowledgement deletes only the version it sent (`EntryStore.CompleteOutboxAsync`), so a change made while a write is on its way stays queued. A merge of "insert then delete" drops the row only while the entry has no Google id; once Google has answered (also an answer stored after the delete, `SetSentAsync`), a delete is queued. A row older than seven days is dropped with a `sync_notice` of kind `not_sent` for its person (2.5), never silently.

A row of `outbox` can only be made for an entry whose calendar has `is_own` (a trigger-free check in the one function that enqueues, plus a test; see rule "write only the own calendar" in 2.2).

### 1.3 `012_tasks.sql` (milestone 4; no longer used)

Own tasks and areas are To-Do's now (7.1). The tables stay with their rows.

```sql
create table area (
  id      uuid primary key,
  user_id uuid not null references users(id) on delete cascade,
  name    text not null,                         -- "Health", "House", "Smart home" (the owner's words, set in the app)
  hue     int  not null default 200,
  unique (user_id, lower(name))
);

create table task (
  id          uuid primary key,
  user_id     uuid not null references users(id) on delete cascade,
  area_id     uuid references area(id) on delete set null,
  title       text not null,
  note        text,
  minutes     int not null default 30 check (minutes between 5 and 600),
  due_on      date,                              -- date it is due, if any
  not_before  date,
  priority    int not null default 2 check (priority between 1 and 3),  -- 1 high
  splittable  boolean not null default false,    -- may be laid in parts of at least min_part_minutes
  min_part_minutes int not null default 30,
  state       text not null default 'open' check (state in ('open','done','dropped')),
  source      text not null default 'hand' check (source in ('hand','google_tasks','app','ai')),
  source_app  text, source_ref text,             -- 1.8
  google_task_id text,                           -- only for the one-time read-in of Google Tasks (read only)
  skip_count  int not null default 0,
  done_at     timestamptz,
  created_at  timestamptz not null default now()
);
create unique index task_source on task(user_id, source_app, source_ref) where source_app is not null;
alter table entry add constraint entry_task_fk foreign key (task_id) references task(id) on delete set null;
```

### 1.4 `013_routines.sql` (milestone 3)

```sql
create table routine (
  id            uuid primary key,
  user_id       uuid not null references users(id) on delete cascade,
  title         text not null,                   -- "Walk"
  kind          text not null default 'routine' check (kind in ('routine','break')),
  minutes       int not null check (minutes between 5 and 480),
  -- how often: a count per period, or every day
  per_period    text not null default 'day' check (per_period in ('day','week')),
  times         int  not null default 1 check (times between 1 and 14),
  days_of_week  smallint not null default 127,   -- bit mask Mon=1 .. Sun=64, which days it may be laid
  window_from   time not null,                   -- earliest start, local time of the person
  window_to     time not null,                   -- latest END (the block must finish by then)
  flexible      boolean not null default true,   -- false = exactly at window_from (a fixed habit)
  min_gap_minutes int not null default 0,        -- between two blocks of this routine on one day
  after_work_minutes int,                        -- "a break after 90 minutes of work": see 4.4; null = not a break rule
  priority      int not null default 2 check (priority between 1 and 3),
  active        boolean not null default true,
  starts_on     date, ends_on date,
  created_at    timestamptz not null default now()
);
alter table entry add constraint entry_routine_fk foreign key (routine_id) references routine(id) on delete set null;

-- Per person: buffers per kind of date, daily limit (one row per person, defaults in code)
create table plan_settings (
  user_id             uuid primary key references users(id) on delete cascade,
  zone                text not null default 'Europe/Berlin',
  day_start           time not null default '07:00',   -- planning window of a day
  day_end             time not null default '21:00',
  max_planned_minutes int  not null default 240,       -- limit of planned (not fixed) minutes per day
  buffer_event_before int  not null default 10,        -- minutes, by kind of fixed date
  buffer_event_after  int  not null default 10,
  buffer_appointment_before int not null default 30,   -- kind 'appointment' (marked by the person on a date): travel
  buffer_appointment_after  int not null default 15,
  horizon_days        int  not null default 14,        -- how far ahead the planner lays
  replan_from_hour    int  not null default 5          -- the morning run
);
create table event_kind_rule (                          -- optional per-title override, e.g. "contains 'dentist' -> appointment"
  id uuid primary key, user_id uuid not null references users(id) on delete cascade,
  match text not null, kind text not null check (kind in ('event','appointment')), unique (user_id, match)
);
```

### 1.5 `014_plans.sql`: planning runs and every change they made

```sql
create table plan_run (
  id          uuid primary key,
  user_id     uuid not null references users(id) on delete cascade,
  by          text not null check (by in ('person','morning','event','ai','api')),  -- what triggered it
  range_from  date not null, range_to date not null,
  input_hash  text not null,                     -- hash of the planner input: the same input gives the same run (idempotent)
  summary     jsonb not null default '{}',       -- counts, the "did not fit" list with reason codes
  ai_reason   text,                              -- the AI's reason when by='ai' (plain text, shown to the person)
  created_at  timestamptz not null default now(),
  undone_at   timestamptz,
  undone_by   text                               -- 'person' | 'ai-limit' | 'auto-conflict'
);

-- One row per entry changed by a run. Enough to put the entry back exactly.
create table plan_change (
  id         bigserial primary key,
  run_id     uuid not null references plan_run(id) on delete cascade,
  user_id    uuid not null references users(id) on delete cascade,
  entry_id   uuid not null,                      -- no fk: an entry may be purged later, the history stays
  action     text not null check (action in ('create','move','resize','retitle','remove')),
  before     jsonb,                              -- null for 'create': {starts_at, ends_at, title, state, deleted_at}
  after      jsonb,                              -- null for 'remove'
  reason     text not null,                      -- fixed code ('fits_window','pushed_by_event','event_removed','ai_request'...) + params; AI adds its words
  undone     boolean not null default false
);
create index plan_change_run on plan_change(run_id);

-- Skips are counted per routine/task and day (section 4.6), kept after the entry is gone.
create table skip_log (
  id uuid primary key, user_id uuid not null references users(id) on delete cascade,
  routine_id uuid references routine(id) on delete cascade, task_id uuid references task(id) on delete cascade,
  day date not null, reason text,                -- 'skipped' | 'no_room' | 'moved_out'
  created_at timestamptz not null default now(), unique (user_id, routine_id, task_id, day, reason)
);
```

### 1.6 `015_fixed_dates.sql` (milestone 2)

```sql
create table fixed_source (
  id        uuid primary key,
  user_id   uuid not null references users(id) on delete cascade,
  kind      text not null check (kind in ('ics_link','birthdays')),
  title     text not null,                       -- "Rubbish collection", "School holidays"
  url_enc   text,                                -- SecretBox: subscription links often carry a secret in the address
  buffer_kind text not null default 'event',
  shared    boolean not null default false,      -- the other person sees these dates too
  busy      boolean not null default false,      -- holidays and rubbish do not block the planner by default; birthdays never
  etag      text, fetched_at timestamptz, fetch_error text
);
create table birthday (
  id uuid primary key, user_id uuid not null references users(id) on delete cascade,
  name text not null, month smallint not null check (month between 1 and 12), day smallint not null check (day between 1 and 31),
  year smallint                                  -- optional, for "turns 40"
);
-- The dates of an ics_link are cached as `entry` rows with origin='fixed', readonly=true, calendar_id=null.
```

The `.ics` fetch is a plain `GET` of an address the person typed, with the same SSRF care as the hub's `about` fetch (http/https only, no redirects to private ranges, 5 s, 1 MiB, never from the pages' input to an internal address); the file is read by base's reader (`Base.Core.Ics`); `Logic/Fixed/IcsParser.cs` narrows its events (a UID is needed, at most 31 days, 200 characters of title) and expands them (daily/weekly/monthly/yearly with `INTERVAL`, `COUNT`, `UNTIL`, `BYDAY`, `BYMONTHDAY`, `BYMONTH`, `EXDATE`, changed dates). An event with a rule it does not apply is left out, never half-read.

### 1.7 Who sees what between the two people

One person's plan reads the other's calendars **only** where the other set `shared_with_family` and at most `family_visibility` (default `busy`). The owner's planner receives the second person's shared calendars as busy intervals **without titles** (the query selects only `starts_at, ends_at` for `busy` visibility; titles stay with their owner's rows and never leave that query). The pages show a family entry greyed with "busy" or the title, by the same visibility. Nothing of the other person's data is reachable by id (DATA-03: every statement names the `user_id`; the cross-person read is one query, `SharedEntriesFor(viewer)`, which joins through the flags and is tested).

### 1.8 `016_apps.sql` (milestone 4): what other apps deliver

```sql
create table app_key (
  id          uuid primary key,
  app         text not null unique,              -- 'notes' (slug, as in about)
  key_hash    text not null,                     -- SHA-256 of a 256-bit key, shown once
  user_id     uuid not null references users(id) on delete cascade,   -- the person whose tasks/dates it delivers (one key per app AND person, see 7)
  can         text[] not null default '{task,date}',
  area_id     uuid references area(id) on delete set null,            -- default area of what it sends
  enabled     boolean not null default true,
  last_used_at timestamptz,
  created_at  timestamptz not null default now()
);
-- Uniqueness is (app, user_id); drop the single-column unique above in the real migration.
```

### 1.9 `017_ai.sql` (milestone 5)

```sql
create table ai_usage (
  user_id uuid not null references users(id) on delete cascade, day date not null,
  calls int not null default 0, tokens_in int not null default 0, tokens_out int not null default 0,
  primary key (user_id, day)
);
create table ai_settings (
  user_id uuid primary key references users(id) on delete cascade,
  enabled        boolean not null default false,       -- the person switches the AI on for themself
  may_enter      boolean not null default false,       -- may it write into the own calendar by itself (else it proposes only)
  daily_calls    int not null default 20,
  weekly_plan    boolean not null default true,        -- the Sunday evening plan
  morning_overview boolean not null default true
);
```

Settings that are installation-wide (hub address and AI key come from the base's hub settings; `ai_daily_calls_cap`; the Google client id and secret are the one `google_client` row, written by the admin only) go through the base's settings with a rule each (OPS-03). Nothing of this goes into environment variables.

## 2. The Google connection

### 2.1 The permission scopes

Source: Google's scope list, https://developers.google.com/workspace/calendar/api/auth (read 2026-11-25 and 2026-12-22). Quoted descriptions are Google's.

| Need | Scope | Google's description |
|---|---|---|
| List the person's calendars (to let them choose) | `https://www.googleapis.com/auth/calendar.calendarlist.readonly` | "See the list of Google calendars you're subscribed to." |
| Read the events of the chosen calendars (also the ones shared with the person) | `https://www.googleapis.com/auth/calendar.events.readonly` | "View events on all your calendars." |
| Make calendars of the app and write there | `https://www.googleapis.com/auth/calendar.app.created` | "Make secondary Google calendars, and see, create, change, and delete events on them." |
| Change the entries of the person's own calendars (decided 22 Dec) | `https://www.googleapis.com/auth/calendar.events.owned` | "See, create, change, and delete events on Google calendars you own." |

Nothing else is asked: never `calendar` (full) or `calendar.events` (would let the app edit every calendar, also those of other people), not the settings, sharing (ACL) or `calendars` scopes. `events.insert`, `patch`, `delete` and `instances` accept `calendar.events.owned` (their reference pages).

**A connection made before the fourth scope keeps working.** Its stored scopes lack `calendar.events.owned` (`outside_accounts.scopes` holds what was granted: the base compares a grant exactly at the connect), so no calendar of theirs can be written (`MayWrite` of `CalendarRow`), and the pages offer "connect again". A new connect asks for all four; the base refuses a grant with fewer (a person who unticks one cannot connect; an existing connection of the same account is then left alone and nothing is revoked). A base change that lets an app name **optional scopes** would let a person connect for reading only (see DECISIONS).

**Whose calendar is the person's own (rule A).** The role in the calendar list must be `owner` **and** the person must be its data owner: it is their primary calendar, or the list's `dataOwner` (set by Google only for secondary calendars, https://developers.google.com/workspace/calendar/api/v3/reference/calendarList) is their account. The role alone is not enough: a calendar of somebody else shared with the right to manage sharing lists as `owner` too (https://developers.google.com/workspace/calendar/api/concepts/sharing). A secondary calendar without a `dataOwner` is read only.

**Not confirmed from Google's pages:** that `calendar.events.owned` covers only calendars the person owns in the sense of data owner (the pages do not define "you own"; the app's own rule above is stricter and does not rely on Google for it); that `calendar.app.created` grants write access only to calendars the app created; the sensitivity class of each scope. The app does not rely on Google for either restriction: it has one write path (2.2).

The app checks, after each consent, the `scope` string Google returns against the four (base).

### 2.2 The one write path

`GoogleWriter` is the only class that sends a `POST/PUT/PATCH/DELETE` of an event to Google. Its calls take an outbox row and resolve the entry's calendar among the person's rows; there is no parameter for a calendar id. It writes in exactly two cases (a source scan and tests hold this):

1. **a calendar the app made** (`is_own`: the own one, the AI's, the person's others), as before;
2. **a Google calendar of the person's own** (`owned`, rule A), with the right granted, the person's switch "In der App bearbeiten" on (`app_edit`, default on) and the calendar read (`chosen`).

**For the AI one switch per calendar** (`ai_edit`, "Die KI darf hier ändern", the owner's decision of 23 Dec): it holds for EVERY calendar, "Plan" and the further ones too, default off, also after an update (`036_ai_freed.sql`), only while "What the AI may see" is "everything" (a constraint of the table; turning the sight down turns it off), set only by the person on the calendar's page (`UpdateCalendar` refuses both AI choices from a caller that is not a browser: `calendar.ai_choice`). The AI's own calendar is free by its making. In a calendar not freed every writing tool refuses with `calendar.not_free`, naming the calendar (only when the AI may see its name) and its page; what has no calendar (routines, the plan's settings, birthdays, feeds, an entry without one) counts as "Plan". The writer asks the same again when a queued write of the AI is sent.

Calendars of other people, calendars where the person is writer, reader or sees busy times only are never written.

**Which entries of such a calendar (rule C).** Only an event the person organises (`organizer.self`, or no organizer) of the plain type (`eventType` `default`), not `locked`, not a `privateCopy`. Birthdays, out of office, focus time, working location, events from Gmail and unknown types are read only, with one sentence why (`entry.g_fixed`: `invited`, `type`, `locked`). Sources: https://developers.google.com/workspace/calendar/api/v3/reference/events, https://developers.google.com/workspace/calendar/api/guides/event-types.

**How they are stored.** As before with `readonly = true` (no general path of the app can write them); they become editable only through the one rule `EntryStore.EditableSql` (rules A to C and the switch; `AiEditableSql` adds the AI's switch and "no guests"). They are read as single events (`singleEvents=true`), so Google does the expanding, with place, note, colour and reminder, the id of the series (`g_series`), the start the date had there (`g_original`) and the number of guests (`g_guests`: **only the number, never a name or an address**; the list asks for `attendees(self)` only).

**Rule D: only what changed.** A change is a `PATCH` with the changed fields only (`EventBody.Changed`; https://developers.google.com/workspace/calendar/api/v3/reference/events/patch: fields not named stay, arrays are replaced), with `If-Match` of the version that was read. Guests, attachments, the video call, visibility, extended properties and anything the app does not know are never sent and so stay. Before every write the event is read again and rules C and E are asked of what Google holds (`GoogleWriter.TheirsAsync`). On `412` nothing is overwritten: the notice keeps the person's values (`sync_notice`, kinds `google_won`, `guests`, `refused`), the entry is read again (https://developers.google.com/workspace/calendar/api/guides/version-resources). A write whose answer was lost is recognised by what the event holds (3.2, "A write that waits"). Note and place longer at Google than the app shows are not rewritten and e-mail reminders stay beside the popups, also in a change of all dates, of this and all following, and of one date that becomes a series.

**Rule E: guests.** When an entry has guests and time, place or title change, or it is deleted, the person is asked first: "inform guests" (`sendUpdates=all`) or "change silently" (`none`). No answer, no write (`entry.ask_guests`). **Every** event write names `sendUpdates`, `none` unless the person chose otherwise (Google's default is not "nobody", https://developers.google.com/workspace/calendar/api/v3/reference/events/patch). The AI never changes or deletes an entry with guests (`entry.has_guests`), in any calendar.

**The latest actor decides** (the owner's rule for a write that waits, `GoogleWrite.Merge`). If the person's own act on an entry (save in the sheet, move, delete, undo, restore) came after the AI's change, the waiting write is the person's: they saw and confirmed the whole entry, and it is sent under their rights, also when the AI's switch is off by then. If the AI's change is the latest, the write is held to the AI's rules: its switch still on, no guests; a move between the app's calendars needs the switch of the one it leaves too.

**A right for the AI goes on only by an act on its switch.** What the AI may see and change of a calendar is a form of its own (`/settings/calendars/{id}/ai`, `CalendarAiPage`): no other choice carries it along. It posts what it showed; when that is no longer so (another tab, the back button, a second tap before the first was answered), nothing changes and the page is shown as it is now.

**Rule F: repeats.** Only this one: the instance is patched or deleted (https://developers.google.com/workspace/calendar/api/guides/recurringevents). All: the master is patched with the changed fields; a new time shifts the whole series in the series' zone (local time stays over a change of summer time), the dates taken out move along; changed single dates may be lost, as at Google, and the sheet says so. This and all following: the old series gets `UNTIL` the day before (a `COUNT` is counted out), a new series begins with a fixed id. In a Google calendar of the person's own both are one outbox step that sees what was done already, so it can be sent again after a crash between the two calls (`GoogleWriter.SeriesAsync`). **The recipe for "this and all following" is not on the API pages read; it is this design.** A rule the app cannot expand exactly (`Recurrence.Exact`: `RDATE`, `EXRULE`, `BYSETPOS`, several rules, a week start that matters, yearly days without a month, a start the rule does not name) is never rewritten: then only "this one". "This and all following" is not offered when the series holds guests, an attachment, a video call or anything a new series could not take along. The app's own calendars have the same three choices (`EntryWrites.SplitAsync`): there the old series' end is an ordinary write of the old entry, and the new entry's row waits for it (`GoogleWrite.Old`), so deleting or changing the new half never drops the cut.

**Rule G:** the planner writes blocks into the own calendar "Plan" only.

**Rule H: taking back.** Every change goes through `EntryWrites` and the journal. A field change is patched back; a deleted event is set `confirmed` again, and when Google does not do that any more a new one with the same content is made (without guests; the person is told, `remade`) (that a deleted event can be confirmed by a patch is **not stated** on the pages read); a series step is answered by the opposite step, only while the event is as the step left it, or, when its answer was lost, holds what it sent (`SeriesUndo`). A series step that was never begun is simply dropped. The journal says "taken back" only when the opposite step arrived ("being taken back" until then); when Google refuses it, the change stands and the person is told. Taking back an entry with guests asks like rule E.

**Rule I: two edits at once.** Google's newer version wins (`If-Match`; the sync, 3.3); ours is kept in a notice.

The app's own calendars carry title, time, `transparency`, place, note, colour, repeat (`RRULE`, `EXDATE`), popups, and `extendedProperties.private` `calApp=1`, `calEntry=<entry id>`, sent as before by `PATCH` (guests added at Google survive). Never sent to Google: the person's name, task area names, notes of tasks, AI reasons.

### 2.3 The flow (web server flow, authorization code)

Source: https://developers.google.com/identity/protocols/oauth2/web-server.

1. The admin has entered **Client ID** and **Client secret** once in the installation settings (2.4); until then the Connect button of every person says "The administrator has not set up Google yet". The person opens Settings, Google. The connect page says plainly: "Google lets the app read all calendars of your account. The app reads and stores only the ones you tick."
2. **Connect Google**: the app builds the authorization URL with `response_type=code`, the four scopes, `access_type=offline`, `prompt=consent` (both needed to get a refresh token; documented), `include_granted_scopes=false`, `state` (random 256 bit, stored as hash in `google_oauth_flow`, also bound to the browser by a short-lived `HttpOnly SameSite=Lax` cookie because the return is a cross-site redirect), `redirect_uri=https://<the app's address>/google/callback`. PKCE (`code_challenge` S256): the web-server page does not mention it, **support for web-server clients is unconfirmed**; the design sends it, and the token exchange is written to work without it; if Google rejects it in the real trial it is switched off by one constant.
3. Google redirects back with `code` and `state`; the callback checks the state hash, the cookie and the person's session, exchanges the code at `https://oauth2.googleapis.com/token` (client secret in the body, never in a URL), checks `scope` (2.1), stores the refresh token encrypted, reads the account's `sub` from the id token if `openid` is added (not asked; `account_label` comes from the primary calendar's id in `calendarList` instead, so no `userinfo` scope is needed).
4. First run after connecting: `calendarList.list` (fills `google_calendar`; all `chosen=false`, `ai_visibility='none'`), then `calendars.insert` with `summary` = "Plan" (a name the person can change in settings; the name is only ever sent to Google, and rename is a `PATCH`, which `calendar.app.created` allows on calendars the app made; **unconfirmed**, otherwise the name is fixed) and the person's zone. The id goes to `google_calendar` with `is_own=true`. The calendar is created **once**; before creating, the app searches `calendarList` for a calendar carrying our marker in its `description` (`calendar-app:<user id hash>`) so a lost database does not create a second one.
5. The person ticks the calendars to read and, per calendar, the AI's visibility (everything / only busy / nothing). The page tells plainly: "Nothing is changed in these calendars. The app only reads them."

**Visibility is two switches per calendar, not one**: `chosen` (the app reads it at all) and `ai_visibility`. A calendar with `ai_visibility='none'` is read for the person's own day view and for the planner (the planner is our code, not the AI) but is never part of anything sent to the AI (section 6.2).

### 2.4 What the owner sets up once in Google's console

Sources: https://support.google.com/cloud/answer/15549257 (clients), https://support.google.com/cloud/answer/15549945 (audience, test users), https://support.google.com/cloud/answer/7454865 (unverified apps). The console's exact menu wording was **not verified by us**; the names below are the ones those pages use.

**Decision of the orchestrator (2026-11-25): one Google project for the whole installation**, made once by the owner, published "in production, not verified", client id and secret entered once in the installation settings (admin only). Each person (the owner, the second person) then connects her or his own Google account through it and clicks through Google's warning once. Never Testing mode.

Once, by the owner, signed in to his own Google account in the browser (the app and the sessions never do this):

1. Open the Google Cloud console, create a project ("Family plan", any name).
2. **APIs & Services, Library**, find "Google Calendar API", **Enable**.
3. **Google Auth Platform**: *Branding* (app name, support mail, developer mail: his own). *Audience*: user type **External**; then **Publish app** so the status is **In production** (not Testing). *Data Access*: add the four scopes of 2.1.
4. **Clients, Create client**, type **Web application**, Authorized redirect URI `https://<the app's public address>/google/callback` (https is required; localhost is exempt; raw IP addresses are not allowed; the host's top-level domain must be on the public suffix list; whether a private suffix such as `.home` is refused is **unconfirmed**, so the app needs a normal domain name). Create. Copy **Client ID** and **Client secret**; the secret is shown fully only at creation (later only its last four characters; "Add secret" makes a new one).
5. Paste both into the app's installation settings, Google (admin only). Then each person presses Connect, sees Google's "unverified app" screen, chooses Advanced, Continue, and ticks the four permissions.

(Menu wording is from the pages named above and was not verified in the console.)

**What Google limits for such a project** (from the three pages above; read 2026-11-25):

| Audience choice | Refresh token | Warning screen | Cap | Fit for two people |
|---|---|---|---|---|
| **Testing** (external) | **expires after 7 days** for any scope beyond basic sign-in (documented) | shown | 100 test users, listed by hand | **Bad:** the connection would break every week. Never used. |
| **In production, not verified** (external) **(chosen)** | no fixed lifetime documented; tokens live until revoked, unused for six months, or a refresh-token cap (100 per account and client) | "unverified app" screen, the person clicks Advanced, Continue | 100 new users over the project's life | **Works** for two. One click-through each. Verification is not needed for two known people (Google's policy page speaks of apps for personal use shared with fewer than 100 people the owner knows personally; the exact bar was **not confirmed**) |
| **Personal mode** (restricted to the creating Google account, no unverified screen, no 7-day expiry; chosen once at creation, cannot be switched later) | as production | none | the creating account only | **Not usable alone:** it would serve only the owner's account, not the second person's. Not chosen. |

**The one known risk of this choice:** if the console, for a private project, offers only a mode tied to the creating account (the Personal mode above), the second person's account could not connect through the owner's project. Google's pages describe Personal mode as a choice made at creation, not as forced. The first real trial (section 9) shows what the console offers; then the owner and the orchestrator decide (fallback: a second project, with the data model changed to a client per connection, a small migration).

In practice: one project, once; two people click through one warning each, and then rarely see Google again. Unused OAuth clients are deleted by Google after six months of inactivity (documented), which is not a risk while the app polls.

### 2.5 Tokens: storage, refresh, deletion

- **Stored** encrypted in `google_connection` with the base's `SecretBox` bound to the person's id (a copy of another person's row cannot be decrypted as theirs). The key is the server key outside the database (`secret.key`). Never logged, never in an audit line, never returned by the API (the settings API says `{"connected":true,"account":"anna@example.com","scopes":[...]}` only).
- **Access token** (about an hour): kept in the row; refreshed by `GoogleTokens.GetAsync(user)` when it expires in less than 2 minutes. One refresh at a time per person (a keyed lock), so two parallel calls do not both refresh. A refresh never returns a new refresh token (documented); the stored one stays.
- **`invalid_grant` on refresh** (revoked, 6 months unused, cap, password change): `status='needs_reconnect'`, `status_reason='invalid_grant'`, sync and outbox stop for that person, the pages show a clear "Connect again" banner, and the hub notice (later) says so once a day. Entries and the plan stay readable; the outbox keeps its rows up to 7 days, then they are dropped with a note (the entries stay).
- **Disconnect** (a button, needs the current session, asks `confirmDialog()`): (1) `POST https://oauth2.googleapis.com/revoke` with the token (best effort, documented), (2) set `refresh_token_enc`, `access_token_enc` to null and `status='revoked'` in one transaction, (3) stop every sync of the person. **What happens to the own calendar and its entries:** the person chooses in the dialog: *keep* (the calendar and the entries stay at Google, the app forgets the link) or *delete the own calendar at Google* (a `calendars.delete` of **our** calendar before revoking, allowed by `calendar.app.created`). Default: keep. The cached read-calendar events of that person are deleted in either case.
- A person deleted in the base (`users` row removed) cascades through every table above; a hook calls the revoke first when a token exists.

## 3. How changes travel both ways (the own calendar)

### 3.1 What is the truth

| Thing | Truth | Why |
|---|---|---|
| What exists in a plan (routines, tasks, rules) | the app's tables | Google has no notion of them |
| An **entry the planner made** (origin `routine`/`task`/`ai`): that it exists and why | the app | the planner can remake it |
| The **time and title of any own-calendar event after the person touched it** (here or in Google's app) | the latest edit by the person | the person's last act is the wish |
| The events of read calendars | Google | read only, cached |
| What was deleted | whoever deleted it last, but see 3.3 | |

The own calendar is therefore **a mirror we write to and an input we read back**, never a second source of plan.

### 3.2 App to Google (within a minute)

Every write by the app (page, planner run, AI, other app) is, in one transaction: update `entry` + insert `plan_change` (if a run) + insert `outbox`. A worker (`GoogleSyncWorker`, a `BackgroundService`, ticking every 10 seconds, nudged at once after a write) takes the oldest due `outbox` rows per person and calls `events.insert / update / delete` on the own calendar, stores the returned `id`, `etag`, `updated`. Failure handling: `429`/`403 rateLimitExceeded`/`5xx` → exponential backoff with jitter (`min(2^n s + random(0..1 s), 64 s)` as Google recommends, https://developers.google.com/workspace/calendar/api/guides/quota), `410`/`404` on update → the event is gone at Google (3.3), `401` → refresh once.

**A write that waits** (migration `031`). Whatever the person does while a write waits, is on its way, was refused or was made and its answer lost, the app and Google end up the same, or a notice keeps the person's version. Four rules hold that:

1. **Begun is not sent.** `outbox.sent` is set and committed before the first call to Google. Only a row that was never begun may be cancelled out (add then delete; never delete then undo, as an earlier delete may have been sent) or dropped. Everything else is answered by a further step.
2. **Every step looks first.** It brings the event to what the entry is, so it may be tried again after a stop at any point and is right whether the try before arrived, arrived in part or not at all. Before each call the row notes every state the event may be in because of it (`Sent`, `EventState`: title, times, free/busy, place, note, colour, reminders, repeat). An event in one of these states, or in the version last known, is as the app left it; anything else was changed by somebody else and is never written over. The read of the calendar asks the same before it lets Google's version win over a waiting change.
3. **Merging loses nothing.** Two changes of one entry are one row with all fields. A choice to tell the guests belongs to the act it was given for: the latest act guests would hear of brings its own (a delete, a restore, a series step, another title, time, place or repeat), a note on top leaves it, a move to another calendar or a change made while disconnected carries none; only an event that has guests is mailed. A change still unsent when its delete went out is found again at a restore, by comparing the entry with the event. A series step is never merged: while one waits, a further change of the series or of one of its dates is refused (`entry.pending`), as the date could be gone or written over when the step arrives.
4. **Nothing goes in silence.** A conflict or a refusal (`google_won`, `deleted_in_google`, `refused`, `guests`), a week without getting through (`not_sent`), a calendar that left the list or a disconnect (`dropped`), a series cut that may be half at Google (`half`): each is a notice with the person's values; then the entry is read again. The disconnect page says how many changes have not arrived.

**A move between the app's calendars is never a loss.** What the app knew of the event it left (the states of an unanswered try, or the version) goes with the removal that waits (`Removal.Tried`, `Removal.Etag`), so a move back before the removal knows that event as its own; and a date of a series that comes back when Google's version wins is said in a notice like any other value. The row remembers where the event is (`GoogleWrite.Home`). Given up (refused, the AI's switch off, a week without getting through), the entry goes back to that calendar and a `return` step confirms the event there again if the move had taken it out (a new one with the same content when Google does not do that any more); that step is tried until it arrives. A disconnect keeps the waiting writes of the calendars it keeps, with their author and moves, and the calendars get their ids back at the reconnect (`google_state.kept_ids`). A change of the AI that waits in a calendar the person made is given up at the reconnect, with a notice: its right there went with the connection.

A test runs seeded random sequences of all of this against the stand-in, which refuses, fails, loses answers and stops the app between two calls, and compares both ends (`GoogleModelTests`; `MODEL_SEEDS=from-to` runs others).

A batch of one plan run (say 40 events) is sent sequentially, a few per second, because Google warns that writing quickly to one calendar can hit operational limits (same page). Quota: 600 requests per minute per user per project; a day plan is far below it.

Result for the person: "What is entered here appears at Google within a minute" holds when Google is reachable and the tick (≤10 s) plus sequential writes finish; a run of 40 blocks takes about 15 s. The entry shows a small "waiting" mark until `google_etag` is set.

### 3.3 Google to the app (what the person did in the phone's app)

For the own calendar and every chosen read calendar, the worker keeps an **incremental sync** per calendar (guide: https://developers.google.com/workspace/calendar/api/guides/sync):

1. First time (or `sync_state='needs_full'`): `events.list` with `singleEvents=true` (the **own** calendar with `singleEvents=false` since 2026-12-11: a series comes whole, with `recurrence`; an occurrence that was changed or cancelled at Google comes with `recurringEventId` and `originalStartTime`, and takes its date out of the series here; migration 014 sets the own calendars to `needs_full` because a sync token of single instances does not fit; place, note, colour, repeat and reminder are kept for the own calendar only), and (to be able to use a sync token later) **no** `timeMin`/`timeMax`: `syncToken` cannot be combined with `timeMin/timeMax/updatedMin/orderBy/q/iCalUID/...` (documented), and with a `syncToken` `showDeleted` cannot be false. So the first full list uses the same parameters as every later one (`singleEvents=true`, `maxResults=2500`) and the app **filters by time on its side** when writing `entry` rows: it stores only today − 7 days to today + 120 days; older and further events are dropped. Recurring events come expanded because of `singleEvents=true`; an infinite recurrence is expanded by Google only up to the page limits, so the window filter also bounds storage. The guide says `nextSyncToken` arrives only on the last page.
2. Later: `events.list` with the `syncToken`; changed events and deleted ones (`status='cancelled'`) arrive; each is applied to `entry`.
   An event the app cannot read (a date that overflows, a broken field) is skipped and logged by count, never applied. In a full read its id still counts as listed, so it is not taken for deleted; an unreadable event without an id makes the list uncertain, and that full read removes nothing (fix round 1, 2026-12-06).
3. `410 GONE` (`fullSyncRequired`, also for ACL changes): wipe that calendar's `entry` rows **of origin `google`** (never the app's own `routine/task/ai/hand` entries of the own calendar: those are matched again by `calEntry` and `google_event_id`) and run step 1.
4. Applying a change to the **own calendar**:
   - Event unknown to us (no `google_event_id` match, no `calEntry`): the person made it in Google's app. New entry `origin='google'`, `pinned=true`, `kind='event'`, **never moved by the planner**.
   - Event known, `etag` unchanged from what we wrote: our own echo, ignore.
   - Event known, changed in Google: update the entry's time/title, set `pinned=true` (the person has placed it), set `origin` to `hand` for a planner entry (it is now theirs), record a `plan_change` (`action='move'`, run null, reason `edited_in_google`) so it shows in the change list, and mark the plan as stale (3.5).
   - `cancelled` in Google: the person deleted it. For a planner entry: `state='cancelled'`, `deleted_at=now()`, and a `skip_log` row of reason `removed_in_google` (it counts as skipped, section 4.6) so the planner does not simply lay it again the same day; for a `hand`/`google` entry: soft delete.

**Conflicts.** Both sides changed the same entry before a sync (a pending `outbox` update exists and Google holds a state the app did not leave there, 3.2): **Google's edit wins** (the phone is where the person looks), our pending update is dropped and a `plan_change` records `conflict_google_won` with the lost values so the person can see and reapply. Reason: a silent overwrite of a phone edit is the worse mistake. If our change was only by the planner (not the person), it is simply re-planned. Updates send `If-Match: <etag>`; the errors page documents `412` for a stale etag, while whether `events.update` accepts `If-Match` is **unconfirmed from the update page itself**; if not, the worker does `events.get` first and compares `updated` (one extra request).

**Our own events deleted at Google by hand while the app still wants them:** treated as "the person deleted it" (above), never silently re-created.

### 3.4 How often, and push channels

| What | Interval |
|---|---|
| Own calendar | about every 60 s while the person had the app open in the last 10 minutes, else every 10 minutes; **backs off** (doubling up to 5 minutes while open, 30 minutes otherwise) after polls that found nothing, back to 60 s at the first change or a page open |
| Read calendars | every 5 minutes (open) / 30 minutes (not open), also **backing off** when nothing changes (up to 15 / 60 minutes) and on every `403/429 rateLimitExceeded` answer (that person's intervals double for 10 minutes); one request per calendar per tick when nothing changed (a sync-token call with no changes is one cheap request) |
| `calendarList` (new or renamed calendars) | every 6 hours and when the settings page opens |
| On opening the day or week view | a refresh of the visible person's own + chosen calendars if the last one is older than 60 s |
| A **Sync now** button | immediate |

A person with 6 chosen calendars polled every 5 minutes is about 1700 requests a day, far below the 600/min/user limit (https://developers.google.com/workspace/calendar/api/guides/quota). Google publishes no daily limit for the Calendar API's standard tier; that page lists none, **unconfirmed beyond that page**.

**Push notifications (`events.watch`) are not used in 1.0.** They need a public HTTPS address with a valid certificate (https://developers.google.com/workspace/calendar/api/guides/push), carry no data (only "something changed"), expire without automatic renewal, and the guide itself says they "are not 100% reliable", so polling has to exist anyway. Polling every minute while the app is open meets "changes in Google appear here" for a family. Push channels are an entry in `docs/IDEAS.md`. **Decided (orchestrator, 2026-11-25).**

### 3.5 When something comes in, re-plan

A change in a **read** calendar, in a person's own calendar, a new routine or task, or a done/skipped mark sets `plan_dirty_from` (a column on `plan_settings`, the earliest day affected). The worker triggers a run for that person for the next `horizon_days` from `plan_dirty_from` after a **60 s quiet period** (debounce, so ten changes make one run), `by='event'`. The result is visible as one run in "Changes", with "moved because: Ben's dentist appointment came in" per block.

### 3.6 Google is unreachable

- Reads: the pages show the **cached** entries with a banner "Last sync 14:32; Google not reachable" (`synced_at` of the connection's calendars).
- Writes: stay in `outbox` with back-off (cap 10 minutes between tries, 7 days kept); the pages show "waiting" marks; the person can still plan, move, mark done. Nothing is lost; the order per calendar is kept.
- `GET /api/health` is **never** `degraded` because Google is down (CONTRACT-01 forbids calling other services for it); `degraded` is set only by named signals of this app: `outbox_stuck` (oldest row older than 1 hour) and `needs_reconnect` for any person.
- Google down for a day then back: the worker catches up in the order it was queued; a flood of 400 outbox rows is rate-limited to 5 per second.

### 3.7 The calendar for the AI (`020_ai_calendar.sql`)

Settings, card Calendars: one row "Calendar for the AI" with a button while a connected person has none; once made it stands in the list like the own one (badge "AI"). A person may give the AI a Google calendar of its own (`MakeAiCalendar`: `[NoTool]`, a right only the person gives; one per person under the person's Google lock, named from the texts, a second press changes nothing). `google_calendar.is_ai` marks it (at most one per person); it is also `is_own`, so sync, series, writes and the bin treat it like the own one, each entry by its own calendar. Where a query means THE person's own calendar (the planner's blocks, `add_entry`, making the own one) it says `is_own and not is_ai`. A calendar gone at Google is made again by the same button as the own one (each calendar with failing writes); through the tool door `recreate_own_calendar` makes only the person's own one again, never the AI's. A disconnect keeps or deletes it with the own one; a reconnect to the same account takes it back by the remembered id (`google_state.kept_ai_calendar_id`). For both calendars of the app, a disconnect that keeps them marks each entry (`entry.kept_calendar`, `022_kept_entries.sql`) and keeps its event id; the reconnect puts it back into the same calendar, so it exists once here and at Google, and queues what was changed or deleted meanwhile. A kept calendar that is gone, or another account: the event ids are forgotten and the entries stay here (blocks and the AI's own are sent to the new calendar).

### 3.8 What changed, and taking it back (`023_entry_change.sql`)

`entry_change` is the journal: owner, time, who (`person` for a browser, `ai` for everything else) and the AI's client name, action (create, change, delete, restore), entry id, the entry's values before and after, the row a write took back (`undoes`) and `undone_at`. Only the entry's own values are stored. It is written in the transaction of the write by `EntryWrites` (every write of a person or a tool passes there and needs an `Author`) and by the planner's "take back" (`PlanStore.TakeBackAsync`); one row per entry written, none for a write that changed nothing. The planner's own runs stay in `plan_run`/`plan_change`. Birthdays added, changed or deleted stand in it too (`028_birthday_journal.sql`: `kind` = `birthday`, the id is the birthday's), written in the transaction of the change, which also makes the dates again; `undo_change` takes them back, never through the tool door. Not journalled: what comes from Google, the dates of fixed sources (feeds, other apps, and the dates a birthday makes), connect and disconnect. A test lists the files that may write entries. Rows go after 90 days, with the runs.

`read_changes` lists the journal and the runs as one list, newest first, with a cursor, filtered by who (all, ai, planner, person) or as the bin (30 days). A tool sees of a calendar no more than 6.6 allows. `undo_change` takes one change back, a row of the journal or of a run, only while the entry is still as the change left it (`calendar.changed_since`) and once; the taking back is journalled. Through the tool door only the AI's own changes, in its calendar or a freed one, and only while the entry is as the change left it (`calendar.only_ai_calendar`, `calendar.not_free`). The page `/changes` shows it by day with "Take back" per change and per run, chips as filters and the bin with "Bring back"; `/plan/runs/{id}` leads there.

### 3.8 What the person is told

`ReadSyncHealth` (no tool; one statement, the person's own rows) is the one answer for the page "Changes" (one notice on top; nothing ever stands above the calendar, whose layout must not jump: the owner, 24 Dec) and the settings (a badge on the calendar's row, the lost connection on the Google card). Causes: the connection is lost (`needs_reconnect`; then nothing else is listed); a ticked calendar in `sync_state='error'` whose last good read is older than 90 minutes (the longest normal pause plus the 30 minutes after a failure); any ticked calendar not read for 24 hours; a write that failed three times and waits for 15 minutes. So one failed round that the normal retry repairs says nothing. `synced_at` moves only with a good read. Only fixed codes and the calendar's own name leave the service (empty for the AI where the calendar is hidden from it); never Google's words or ids. The notice goes away by itself. "Try again" is `SyncGoogleNow` (throttled): every ticked calendar is due at once and the answer says whether the round worked.


### 3.9 The person's calendars in the views (`024_calendar_colour.sql`)

Colour: the calendar list's `backgroundColor` is kept (`google_calendar.google_color_hex`); the person may pick one of the ten category colours in the calendar's settings (`color_choice`, "as in Google" is the default; `SetCalendarColour`, `[NoTool]`, kept by the app only, the scopes allow no write of the list). `CalendarColours` (pure) puts a Google colour on the nearest category colour in OKLab with lightness counting half. Views, search page, agenda and widgets colour an entry by the colour chosen for the entry, else its calendar's; routines, tasks, fixed dates (birthdays, feeds) and the family's busy times keep theirs. The year view shows dots only, without colour.

Hidden (`025_calendar_shown.sql`): `google_calendar.shown` (default true) is apart from `chosen` (read at all). A hidden calendar is not drawn in the views, the search and the widgets, but it is still read and still busy for the planner, the hints and the free time, and the AI's tools see it as before. `SetCalendarShown` (`[NoTool]`, one statement) is the service a tick in the side menu will use; for now a switch on the calendar's settings page.

More calendars (`026_more_calendars.sql`): a person makes (name, colour), renames and deletes up to 20 calendars of their own (`MakeCalendar`, `RenameCalendar`, `DeleteCalendar`, all `[NoTool]`). The app made them, so it writes there: `is_own` plus `is_extra`; where THE own calendar is meant (planner, `add_entry`) it says `not is_ai and not is_extra`. The sheet and the quick entry offer a choice when there is more than one (default the own one, the last choice is not stored); the AI's calendar is offered only for an entry that is in it. The choice is no field of a tool. Moving (`EntryWrites.RehomeAsync`): the entry keeps its id; its outbox row is an insert that carries the events still to remove from the calendars it left (`outbox.removals`), the writer removes them first; a read of a left calendar ignores those events until then. An event with guests is never removed and made anew: within one account it is moved with Google's `events.move` (id and guests stay), and every move of an entry with guests asks first what they are told. Occurrences Google had changed (entries of their own) stay where they are. Delete: at Google for good, then here each entry is deleted like any (journal, bin) and stands as one of the own calendar, so it can be brought back there. A disconnect that keeps the app's calendars remembers these too (name, colour, shown) and a reconnect to the same account takes them and their entries back. What the AI may see is the person's choice on every calendar, also on those the app made (`GoogleStore.AiAll`, `AiAny`): "Plan" and every new calendar start at "nothing": the person frees each one themself (a "Plan" from before keeps what was chosen); only the AI's own calendar is always open to it. An entry the AI may not see cannot be changed by its tools either (`AiCalendar.RefusalAsync` answers not found).

### 3.10 Several reminders per entry (`027_reminders.sql`)

An entry has up to five reminders (Google's limit), each the minutes before the start (`entry.reminders`, sorted, each once). Both ways with Google's overrides; `useDefault` stays while the list is unchanged, and the calendar's default popups are kept (`google_calendar.default_reminders`) to show. The sheet has one row per reminder and "add reminder", a post that shows the page again with one row more (no script). The worker sends each reminder of each occurrence once (`entry_reminder` has the minutes in its key). The minutes are a duration before the start, as at Google, also across a change to summer time. The tools `add_entry`, `move_entry`, `add_plan_entry`, `move_plan_entry` take `reminders` and still the old `remindMinutes`. The migration moves the single values over, the sent marks and the journal's snapshots included.

### 3.11 Duplicate

The sheet's "Duplicate" (entries the person may change, not the planner's blocks) is a link to `/entries/new?copy={id}`: the new-entry sheet with the same values, the date empty and focused; nothing is saved before "Save". An entry over several days keeps its length; a repeat is copied (an end before the new date is left out), dates taken out are not, guests never (the app keeps none).

### 3.12 Calendars as files (`033_calendar_import.sql`)

Settings, "Google and calendars", card "As a file (.ics)".

**Out** (`ExportCalendar`, `[NoTool]`, `entries.read`): one of the person's calendars, or all together, as one `.ics` file written by base's `IcsWriter`. It holds what the app holds of them (of a calendar only read, only what the person sees): title, times, all-day, place, note, repeat with removed dates, changed dates (of series that came from a file; a changed date of a Google series is a date of its own), reminders, busy or free. Birthdays (yearly all-day) and the planner's blocks only when switched on; birthdays come with "all" only. Never: account addresses (also a calendar named by one gets a neutral name), ids of Google, guests, other people's entries, subscribed links or their entries. No colour: the writer has no field for one (a base gap). The UID is the file's own for an entry that came from a file, else a hash of the entry's id (the id itself would give Google's event id). At most 20000 entries; the answer is `no-store` behind session and right, the file name is made of letters, digits, blank, dash and underscore.

**In** (`PreviewImport`, `ImportStep`, `UndoImport`, all `[NoTool]`, `entries.write`): one page, three steps, works without script. (1) A file (at most 10 MB and 5000 entries; a file with more is refused whole) and a calendar the app made. (2) What it holds, what is new, there already, newer or changed here, and what is not taken and why. Nothing is written. The file is not kept (a larger upload is buffered in a temporary file by ASP.NET for that one request only): the parsed entries wait in memory (`ImportDrafts`: one per person, four in all, 10 minutes, taken once). (3) "Einlesen" runs in the app, not on the request (`ImportRunner`, stopped only by the app's own stopping): 250 entries per transaction through `EntryWrites` (advisory lock 7, as the planner; a series and its changed dates never parted), progress as a job of base's (`JobRuns`) on the same address (`/settings/calendar-import/progress` is its poll). A second tap or tab sees the running one; a second file, or a take back of another line, waits and says so. An import that does not reach the end says how far it came and why, never a result. A sign-out, a blocked person or a changed role stops the work at the next batch.

- **Not taken, never bent** (`IcsImport`): a rule the app's expansion would not show as written (`Recurrence.Exact`), "this and all following", extra single dates, an unknown zone (or, for a series, a zone only the file describes), more than 14 days, outside 2000 to 2100, more than 500 dates taken out, a cancelled entry; a series whose changed date cannot be kept or read (base's reader does not name the event it leaves out, so the app counts the changed dates per UID in its own pass over the same text). Guests, organiser, attachments, links, colours and alarms by mail are never taken; long text is cut and the preview says so.
- **Twice makes nothing twice**: `import_entry` knows each entry by UID and, for a changed date, the date. The same values: there already. Other values, not older (`SEQUENCE`, `LAST-MODIFIED`): updated only while the entry is as the last import left it, else "changed, left alone". An entry that was deleted (in the bin, with its calendar, or by a take back) counts as not there: reading the file again brings that same entry back (as the file says, or as the person had changed it), so the bin cannot make a second one. A changed date an earlier import made that a newer file no longer holds (cancelled there, or as the series says again) is removed, while unchanged. The person's own export is recognised by its hashed UIDs. This is per person, over all calendars.
- **Journal**: no `entry_change` rows. The Changes page shows one line per run (`import_run`), "take back" removes what the run made and restores what it updated, both only while unchanged; what stays is counted. A stop of the app in the middle is said on the line ("incomplete 1500 of 5000", "partly taken back"); reading the same file again, or the button, finishes it. Take back and import lock in one order (the person's lock, then the run's row); a run being taken back gets no more rows. Take back keeps a series the person changed together with its changed dates, and after import or take back a living series never shows a date that is also its own changed entry.
- **Google**: the writes carry `outbox.bulk` and wait behind every other write of the person; the worker's pace (25 per person and round of 10 s) is the limit, so 5000 entries take about 35 minutes. `outbox_stuck` does not count an import that has not failed.
- **Base gaps**: the writer and reader have no colour field; the reader gives an e-mail alarm like any alarm (the app strips those first).

### 3.13 Files of an entry (`037_entry_files.sql`)

A person attaches up to 10 files to an entry of their own (also a read-only one of a calendar of theirs; not a subscription's or a fixed date, whose rows are made anew at each read). The bytes and their row are base's (FILE-01: sniffed type, `files.max_mb`, the person's space; no links, `Share = false`); `entry_file` says which entry shows them. A file is reached only as its owner (base's `/files/{id}`; html and every other type not on base's list is a download). The window of an entry lists them and leads to `/entries/{id}/files` (base's `FilePick`, which cannot stand in a dialog): each file once with its menu (open, download, "In Dateien speichern", "Entfernen" with Undo), below it the pick; saving goes back to the calendar the person came from. The window of a saved entry asks before it is left with something typed (base's `LeaveGuard`).

**Attachments stay in this app: nothing of them goes to Google, to the AI's tools, to .ics files or to the family's view.**

A deleted entry keeps them while it is in the bin. A trigger puts a file no entry shows into base's bin: taken off by the person it stays there base's 30 days; gone with its entry row (the purge after 30 days, a disconnect, a calendar no longer listed) it is dated back, so base's next hourly round removes row and bytes. A date of a Google series shows the files of the other dates of it (`series`); the row that holds them hands them on when it goes. A changed single date of a series of the app's own calendars, and the new series of "this and all following", get the files the series had then (the same stored file). "Duplicate" copies none.

## 4. How a plan is laid (the planner)

A **pure function**, namespace `Planner`, no clock, no DB, no network, no randomness (CODE-05: the time comes in as input). `Plan(PlanInput) → PlanOutput`.

### 4.1 Input

```
PlanInput
  Now: instant                        // from the TimeProvider
  Person: PersonSettings              // zone, day window, max planned minutes per day, buffers per kind, horizon
  Range: days [from, to]
  Fixed: list of FixedDate            // from BOTH people where visible (1.7): start, end, kind (event|appointment|birthday|holiday),
                                      //   busy, owner (me|other), visibility (all|busy), pinned entries of mine too
  Pinned: list of PlacedBlock         // blocks already in place that must not move: every entry with pinned=true or origin=hand,
                                      //   and every entry with state=done (done is history, it still occupies its time)
  Routines: list of Routine           // see 1.4
  Tasks: list of TaskInput            // open tasks: minutes, due, not_before, priority, splittable, area
  History: list of DayRecord          // per routine and day: done, skipped counts; per task: skip count
  Previous: list of PlacedBlock       // blocks the planner made earlier and that are not pinned (candidates to keep or move)
```

Fixed dates of the other person count as busy for **my** plan only where I may see them (`busy` flag derived from visibility); an `all`/`busy` difference changes nothing in the planner (only the block's label in output).

### 4.2 Output

```
PlanOutput
  Blocks:    list of Block            // id (stable: hash of routine/task id + day + part number), what, start, end, reason code
  Moves:     list of Move             // Previous block id → new start/end, reason code ('pushed_by_fixed','better_fit')
  Removed:   list of RemovedBlock     // Previous block that no longer fits or whose source is gone, reason
  Unplaced:  list of Unplaced         // what did not fit: item, day or week, reason code ('no_free_window','daily_limit','due_before_room','needs_longer_than_any_gap'), and the next best day if any
  Warnings:  list of Warning          // overlap of two people's fixed dates, missing buffer between two fixed dates
```

Stable block ids make runs idempotent: the same input twice gives the same output, so a repeated run changes nothing and writes no `plan_change` (tested).

### 4.3 The rules, in order

1. **Free time per day**: `day_start..day_end` of the person, minus every `Fixed` date that is `busy` and every `Pinned` block, each widened by its kind's buffer before and after (`buffer_event_*`, `buffer_appointment_*`). Overlapping widened spans merge. All-day dates block nothing unless marked `busy`.
2. **Daily limit**: planned minutes per day (planner-made blocks only, not fixed dates, not pinned hand entries) never exceed `max_planned_minutes`; it is a hard limit for tasks and a soft one for routines of priority 1 (a routine of priority 1 may take the day to the limit but not above).
3. **Never moved**: every `Pinned` entry and every entry with `origin='hand'`, `pinned=true`, or `state in (done, skipped)`. They are obstacles, never subjects. (The pinning rule is also how an edit in Google's app is respected, 3.3.)
4. **Routines first**, by priority then by how few places they fit, day by day from `Range.from`:
   - Which days: `days_of_week`, `starts_on/ends_on`; `per_period='day'` means `times` blocks per day, `'week'` means `times` per week spread over the allowed days, **preferring days with the most free time and not two days in a row** where possible.
   - `flexible=false`: exactly at `window_from` for `minutes`; if the slot is not free, the routine is `Unplaced('no_free_window')` for that day (a fixed habit is never shifted).
   - `flexible=true`: the earliest free gap inside `window_from..window_to` where the block fits with `min_gap_minutes` to its sibling; ties go to the **most free time around it** (do not butt up against a date), then earliest.
5. **Breaks**: a routine with `after_work_minutes = N` is laid as follows: walk the day's planner-visible timeline; whenever **N minutes of consecutive busy time** (fixed busy dates and planned task blocks back to back, with gaps under 5 minutes counted as continuous) accumulate, a break of `minutes` is inserted at the earliest gap after that point inside the day window. A break is never laid in a day with no work blocks.
6. **Tasks**: sorted by `(due_on, priority, skip_count desc, created_at)`. A task is laid on the earliest day on or after `max(today, not_before)` and **before** `due_on` that has a free gap of `minutes` and daily headroom; `splittable` tasks may use several gaps of at least `min_part_minutes`; the last block should end at least one day before `due_on` when possible (a task due tomorrow is not laid at 23:00 tomorrow). A task that does not fit before its due date is `Unplaced('due_before_room')` and also produces a `Warning` in the weekly view. A task without a due date is laid only into days that remain **under 80% of the daily limit**, so due-dated work keeps room.
7. **Realistic beats full**: a block never starts less than `buffer` after a fixed date, and the planner leaves at least one free gap of 30 minutes in the middle of a day with more than 4 planned hours (a soft rule, dropped before something unplaced).
8. **Previous blocks stay if still valid**: a `Previous` block whose slot is still free and whose source still exists is kept at the **same time** (no churn); otherwise it moves to the next best slot and appears in `Moves` with a reason. Churn is the thing the person feels, so staying put is part of the algorithm, not an optimisation.
9. **Done and skipped**: today's blocks with `state=done` are history; a block in the past that is still `planned` at the morning run becomes `skipped` (see 4.6) and is **not** re-laid in the past.

### 4.4 Re-planning when a date comes in

The trigger is 3.5. The run's `Range` is from the earliest changed day to `Now + horizon`; days before `Now` are never touched; blocks starting in the next 30 minutes are treated as pinned for that run ("it is happening"). Previous blocks that now collide with the new date are the only ones that move (rule 8), each with reason `pushed_by_fixed` and the date's id so the Changes page can say "moved by: Ben's dentist (Tue 15:00)". Routines of lower priority and later days absorb the push first.

### 4.5 What it never moves or deletes

- Anything the person placed by hand (`origin='hand'`), any pinned entry, any entry `done`.
- Any event in a read calendar (readonly).
- Any event of the own calendar the app did not make (`origin='google'` in the own calendar): a person's own entry at Google. The planner treats it as busy and pinned.
- It **removes only blocks it made itself** (`origin in routine, task, ai`) and only through a run (so it is in `plan_change` and can be taken back). Deletion of an entry by hand is the person's act (and soft: `deleted_at`).

### 4.6 How "skipped" is counted

- A block is `skipped` when the person taps Skip, **or** when the morning run finds it `planned` and entirely in the past, **or** when the person deletes it in Google (3.3). Done: tap Done, or untouched by anything is **not** done.
- A block the app skips is marked `lapsed` (4.9).
- Each skip writes a `skip_log` row (per routine or task and day; at most one per reason per day) and, for tasks, increments `task.skip_count`.
- Skipped is not silent: the Routines page shows the week per routine and the window the last four weeks (the planner does not change a routine by itself).
- Skip counts raise a task's sort order (rule 6) so it does not sink forever; a task skipped 5 times is suggested for dropping.
- Skipped blocks are not counted against the daily limit.

### 4.7 Undoing one run

`plan_run` + `plan_change` hold, for each change, `before` and `after`. **Undo a run** = in one transaction, for each change newest first: restore `before` if the entry is still in the state `after` (same time and title and not edited since); if the person edited it since (it is pinned or `updated_at` is later), **leave it alone** and mark that change `undone=false` with the run's `undone_by` note ("2 of 14 changes were kept because you edited them since"). Each restored entry enqueues the matching `outbox` row, so Google follows. A `create` is undone by soft-deleting the entry (and `delete` at Google); a `remove` by restoring it (and an `insert` at Google); `move`/`resize` by writing `before` back. Undo of an undo is not offered; run again. Undo never touches an entry whose origin is `hand` or `google`. A run older than 14 days cannot be undone (its history stays).

### 4.8 Tests of the planner (pure, no DB)

A table of cases (given fixed dates and routines → expected blocks): buffer around a date; daily limit; fixed routine with an occupied slot; weekly routine spreads over days; a break rule; due date beats no due date; splittable task; unplaced with reason; new date pushes only colliding blocks; pinned never moves; running twice changes nothing; summer-time change keeps the local time of a routine; midnight-crossing events; all-day dates; the other person's busy blocks; 100 tasks on 14 days run in under 200 ms.

### 4.9 Routines: mark, week and the person's acts

**Mark** (`040_routine_marks.sql`): `routine.colour` (0 to 9) and `routine.icon` (a name of `RoutineMarks.Icons`), both may be empty. `RoutineMarks.Effective` (pure) gives the rest when read: colours in the order of creation from a fixed order without 8 (red), one twice only when nine are taken; the symbol after a word of the title, else `check-circle`. No tool takes or says either; a change keeps them unless the person's page sets `SetMark`.

**Week** (`ReadRoutineWeek`, `[NoTool]`, a Monday): per routine seven local days from the blocks of the routine (entries of origin `routine`; cancelled or deleted never count), in the person's zone. A block is *done*; *planned* (open and not over); *missed* (open and over, or skipped by the app: `entry.lapsed`, `041_block_lapsed.sql`, set when the planner skips what nobody decided, cleared when a person sets a state); or *skipped* (left out by somebody). A day: all done → done; anything planned → planned; else anything missed → missed; else skipped (also partly done, partly left out); no block → none. Time and entry are of the block a tick acts on; with several blocks `done` of `of` stand instead of the time. **Tick** (`TickRoutineDay`): the first open block of the day is done (a missed one counts as open), else the first left out, else (all done) the last is open again, set the way `SetBlockState` sets it (`BlockStates`); a day without a block is not found. `UndoTickRoutineDay` puts the old state back (a missed one lapsed again) while the block is as the tick left it.

**Does not fit** (part of the week read): from the last run's `unplaced` of that week, while the day (or week) is still ahead. The sentence names a date only when the routine has one day left to go on and exactly one date alone (with its buffers) leaves no room in its window: "Samstag ist voll: <title>"; a date of the family is never named ("Samstag ist voll"); else the planner's `plan.why.*`. One suggestion: the first free place of today and the six days after, by `RoutineSlots.Free` (`AiFreeTime.Slots` over the dates of the person and the family, less routine and task blocks; the person's day window and buffers, also outside the routine's window), a day without a block of this routine first. **Take it** (`PlaceRoutine`): checked again under the planner's lock in the transaction that writes (`routine.slot_taken`), then a pinned block with the plan key `routine|day looked for|p...`, journalled (Changes), queued to Google. The week counts blocks in the period and those with that key, so the note goes without a new run. `UndoPlaceRoutine` deletes it (not "cancelled": the planner may lay that day again) while unchanged. A pinned block counts for the day (weekly: the week) in its plan key, not the day it lies on (`DayPlanner.StandsFor`; also a block the person moved): taking Wednesday for Monday leaves Wednesday its own block. A run reads such a block also when it lies before the days it plans.

**Pause, delete, change and their undo** (`042_routine_undo.sql`; the services are `[NoTool]`, the AI's `update_routine` and `delete_routine` keep their rights and marks). A delete **sets the routine aside** (`deleted_at`, 30 days, base's bin) instead of deleting it and putting it back from a copy: the row, its `ai_made`, its marks and the blocks' reference to it simply stay, so nothing has to be rebuilt and nothing can be lost in a copy; every read and the planner leave such rows out (the colour order still counts them). Pause and delete take the blocks ahead as one plan run (kept in `routine.removed_run`); `UndoPauseRoutine` and `UndoDeleteRoutine` take exactly that run back without pinning (`PlanStore.UndoAsync(pin: false)`). The blocks of a set aside routine cannot be brought back from Changes. `UpdateRoutine` keeps the values before in `changed_from`; `UndoUpdateRoutine` writes them back once (the planner lays again by them; blocks it moved in between are not moved back). `ResumeRoutine` is undone by `UndoResumeRoutine`. **Only that change** (`043_routine_revision.sql`): every change of a routine counts `revision` up; an undo offer carries the number after its change (`RoutineChange`; a delete leaves it one above) and does nothing once it moved on (`routine.changed_since`).

## 5. Plan runs in practice

`Plans.Run(user, range, by)`: loads inputs (1 query per table, only the person's rows plus the shared flags), calls `Planner.Plan`, compares `input_hash` with the last run's (equal and nothing dirty → no new run), applies blocks/moves/removals to `entry` + writes `plan_run` + `plan_change` + `outbox` in **one transaction** (DATA-01). The morning run is `by='morning'` at `replan_from_hour` local time (the worker checks every minute against the person's zone; once per day, recorded). A run triggered by a page is synchronous and returns the summary; by an event, asynchronous.

## 6. The AI

Off unless the person switched it on **and** a hub with the `ai` scope is connected (`AiGateway.Available`). Without them: every AI endpoint answers `503 unavailable` with code `ai_off`, the pages hide the AI parts, and the app plans (the planner is not AI) exactly as before. CODE-01 / the working rule "every app of the family works alone" holds.

### 6.1 How it reaches the AI

Through the hub's gateway (`docs/AI-GATEWAY.md` in JulOS): `POST <hub>/api/ai/v1/chat` with `Authorization: Bearer <app key>`, `model: "default"`, `stream: false`, `maxTokens` ≤ 2000, `effort: "low"`. The key lives in the base's hub settings (encrypted, never an environment variable). Errors map: `ai_disabled`, `provider_unavailable` → "AI is not available now"; `budget_exceeded`, `rate_limited`, `plan_limit` → "AI is used up for now" with the `resetsAt`; the app never retries a budget error. Hub budget (per app) sits on top of the app's own per-person limit.

### 6.2 What it is given, and what never

Built by one function, `AiContext.Build(user, range)`, which is the only way anything reaches `Ai/`:

- **Given:** the person's own entries of the range in the own calendar (title, time, kind, origin, state); the person's routines and open tasks (title, area name, minutes, due date, skip counts); plan settings (windows, limits, buffers); **read-calendar events only per that calendar's `ai_visibility`**: `all` → title, time (and no description, no attendees, no location, no links: never sent in any mode), `busy` → time only, titled "Busy", `none` → not included at all (not even as "busy"); the other person's shared calendars at most `min(my ai_visibility for it, the owner's family_visibility)`, **and never the other person's own entries or tasks**; the current date and the person's zone.
- **Never:** tokens, client values, account labels, calendar names, calendar ids, `google_id`, attendees, descriptions, locations, conference links, notes of tasks (unless the task note is typed in the AI request itself), names of the person or the family, `source_ref`s, any entry of a calendar with `none`, any content of the other person. Entry texts are untrusted input: they enter the prompt inside a data block with the instruction that the block is data, and the AI's answer is **never executed as instructions**; it is parsed as a fixed JSON schema (below).
- A test builds a database with a calendar of each visibility, a private title, a description and an attendee, runs `AiContext.Build`, and asserts the output string contains none of the forbidden strings and no title of a `busy`/`none` calendar (the same "search every table and the log for a text" style as the hub's own test).

### 6.3 In words becomes an entry

"Dentist next Tuesday at 3, one hour" → `POST /api/ai/parse` (session): the app sends the sentence, today's date, the zone, and the person's free-time summary for the date asked; the AI answers with **JSON only** (`{"intent":"add_entry","title":"Dentist","start":"2026-12-01T15:00","minutes":60,"kind":"appointment","reason":"..."}`; other intents: `move_entry`, `add_task`, `add_routine`, `question`). The server validates it with the `Validator` (types, ranges, within 1 year), **resolves the entry reference to an id of the person's own entries** (never a free id from the AI), and **shows it as a preview** the person confirms, unless `may_enter` is on and the intent is `add_entry`/`move_entry` of a planner block or a new `hand`-like entry for the AI, in which case it is applied at once, as an `ai` run (6.5). Anything beyond "enter into the own calendar" (delete, change a hand entry, touch a read calendar, change settings) is **never done by the AI**; at most it is suggested as text.

### 6.4 Weekly plan and the daily overview

- **Weekly plan** (Sunday evening, or on demand): the planner runs first (deterministic), then the AI is asked to **review** the result: which unplaced items to drop or shorten, overlaps and missing buffers between the two people (the planner's `Warnings` are the source), in at most 5 bullet suggestions with `reason`. Output is a short text + optional structured suggestions (`move`, `shorten`, `drop`) the person accepts one by one. With `may_enter` on, suggestions of kind `move` of planner blocks are applied as an `ai` run; shortening and dropping always ask.
- **Daily overview** (morning, after the morning run): text of at most 6 lines: the dates, the walk and breaks, the first tasks, what did not fit, one warning if any. **Fallback without AI:** the same overview is built by plain code from the day's entries (a template), so milestone 6's overview works with no AI; the AI only rewords it. Stored in `day_overview(user_id, day, text, made_by 'plain'|'ai')`.

### 6.5 Every AI change recorded and taken back

An AI change is a `plan_run` with `by='ai'`, `ai_reason` = the AI's reason (the person's own words are not stored there), and its `plan_change` rows. It appears in the Changes page with a label "made by the AI", the reason and a **Take back** button for the change and for the whole run (4.7). The AI writes only through `Plans.Apply`, which is the same code path as everything else, so it can only touch the own calendar (2.2), never a pinned or hand entry (4.5), and never exceed the daily limit of planned minutes. Reverting a whole AI run is one tap.

**Daily limit per person:** `ai_settings.daily_calls` (default 20), counted in `ai_usage` **before** the call (a call that would exceed the limit is refused with `ai_limit`; a failed call still counts); reset by the person's local day. The hub's own budget is an upper bound. A cap on the sum of both persons' calls per day is an installation setting.

### 6.6 The tools of the AI door (`POST /api/mcp/v1`)

**Writing (2.2).** The AI adds and changes without asking, but only where the person freed the calendar one by one (`ai_edit`, "Plan" too; `read_calendars` says `aiMayEdit`); never an entry with guests, never an invitation or a mail to guests (no tool has a field for it). Every write names `GoesOut = false`; every answer with titles, places, notes, names or changes names `ForeignText = true`. **Deleting always asks** (`Danger.Dangerous`), and so do `undo_delete` (it can bring back what the person deleted) and `choose_calendar` (un-ticking forgets what was read). **Without asking the AI takes back only what it did itself and nobody changed since** (`undo_add_entry`, `undo_add_routine` with `routine.ai_made`, `undo_move_plan_entry`, `undo_delete_plan_entry`, `undo_change`, `undo_run` of its own run); otherwise the call is refused and says which tool asks, or that the person takes it back in the app. "Made by the AI" is an entry it added anew: a date moved out of a series is not, and an undo of the AI never deletes (entry, date or repeat) what it did not make; "unchanged" includes the calendar (the Google calendar, so a reconnect does not count). A series in a Google calendar it takes back only while it never left the app. **A change of the AI keeps what it leaves out**, and ending or shortening a repeat is refused (`calendar.series_shorten`): that is a delete. A waiting write that holds the person's change and the AI's on top, when the right is taken back: the entry goes back to the person's values, those are sent, and a notice says so (`EntryStore.TakeBackAiAsync`). The series services (`ReadSeries`, `ChangeSeries`, `DeleteSeries`, `DeleteAsked`) are `[NoTool]`: the AI changes one date of a series of a Google calendar at most.

Every action a person can do here is a base `[Tool]` (TOOL-01), except what is the person's alone: connecting Google, what the AI may see of a calendar (`UpdateCalendar` carries `[NoTool]`; the tool is `ChooseCalendar`, whose input has no field for it, so the AI cannot give itself more sight), the keys of other apps, `add_fixed_source` and `update_fixed_source` (a feed address makes the server call out), `parse_words` (the AI's own use), `restore_entry` (an AI never restores for itself) and the task, area and import services (they move to To-Do). A tool is the same service a page calls (DATA-03: the person is `c.UserId`, so person B gets `not_found` for A's entry on every tool). Text for a model is in `Texts/tools.en.txt` (one line per tool and per argument), the title and short text of the page "AI tools" in `aitool.*` of `de.txt` and `en.txt`.

| Tool | Op | Danger | Undo |
|---|---|---|---|
| `undo_change` (only the AI's own changes, in a freed calendar, at the tool door, 3.8) | write | routine | none: it is the taking back; its own row can be taken back |
| `read_changes`, `read_entries`, `read_entry`, `search_entries`, `find_free_time`, `read_hints`, `read_overview`, `read_routines`, `read_plan_state`, `read_plan_runs`, `read_plan_run`, `read_plan_settings`, `read_calendars`, `read_fixed_sources`, `read_fixed_birthdays`, `read_notices` | read | none | none |
| `add_entry` (main; `calendar`: another calendar the person freed) | write | routine | `undo_add_entry` |
| `add_plan_entry` (main), `move_plan_entry` (main) (only the AI's calendar, 3.7) | write | routine | `undo_add_entry`, `undo_move_plan_entry` |
| `delete_plan_entry` | write | dangerous | restore by the person: `RestoreEntry` |
| `move_entry` (main), `move_occurrence`, `set_block_state` (main), `update_routine`, `update_plan_settings`, `write_notice_seen`, `send_as_task`, `refresh_fixed_source`, `recreate_own_calendar`, `refresh_google_calendars`, `add_fixed_birthday` / `update_fixed_birthday`, `sync_google_now` | write or execute | routine | none: an undo of a change needs the old values, which the base's undo (an id only) does not carry, and the base records changes only for a write, not for an execute service |
| `add_routine` | write | routine | `undo_add_routine` |
| `plan_now` (main) | execute | routine | none as a mark (an execute service gets no journal from the door, so the history could not offer it); `undo_run` is a tool of its own and takes the run id from the answer (`runId`) |
| `delete_entry` | write | dangerous | restore by the person: `RestoreEntry` (the base archives the row) |
| `delete_occurrence` | write | dangerous | restore by the person: `RestoreOccurrence` (the date is archived, the person puts it back from "what my AI did") |
| `undo_delete`, `choose_calendar` | write or execute | dangerous | none |
| `delete_routine`, `delete_fixed_source`, `delete_fixed_birthday`, `disconnect_google` | write or execute | dangerous, `NoUndo` | none: the tool door always asks and shows no undo |

**The planner** counts an entry of the AI's calendar like a date the person made (busy, never moved); origin `ai` tells it was made by the AI, and the words preview may move one like a hand entry.

**The AI's own calendar (3.7).** The three `*_plan_entry` tools reach only entries of the calendar with `is_ai`; any other id is `not_found`, and without that calendar they answer `calendar.no_ai_calendar`. They are three tools because the base frees a tool as a whole, never per value. `delete_plan_entry` asks like every delete and is put back by the person; the others have an undo that is a tool (`undo_add_entry` for an add): `undo_move_plan_entry` reads what the AI's move replaced from the journal (3.8; refused with `calendar.changed_since` when the entry changed since), a delete is the soft delete and its undo restores the row. The other write tools (`move_entry`, `move_occurrence`, `delete_entry`, `delete_occurrence`, `set_block_state`, `undo_add_entry`, `undo_delete`) refuse an entry of that calendar for a caller through the tool door with `calendar.use_..._plan_entry`; on the pages the person edits, moves and deletes it like any other.

A restore is never a tool (the base stops the start if it is: an AI never restores for itself, TOOL-06). `search_entries` looks at the person's own rows and the calendars they read; what the family shares is a busy time without a title, so it is not searched. `find_free_time` is the pure `AiFreeTime.Slots` over the planner's own busy data (`PlanStore.BusyAsync` and the family's busy times), the person's day window and the buffers of the kind of each date.

**What the AI may see at the door.** A caller that did not come in a browser (`Caller.Via`: token, hub, rule; the one helper `AiSight.SeesAsAi`) reads with the AI's eyes, decided in the SQL so a hidden word never leaves the database. The own calendar and dates without a calendar: everything. A read calendar by its `ai_visibility`: `all` everything; `busy` only its busy entries, without title, place, note and colour; `none` no row (`read_entry`: not found). `search_entries` looks only at entries whose words are open, so an "only busy" one is never found by them. Family: the lower of the owner's `ai_visibility` and `family_visibility`, a title only when both are `all`. `read_hints` and `read_overview` are made from the same reads (a stored AI wording is not handed out). `find_free_time` leaves `none` calendars out and says so in `someCalendarsHidden`. `read_calendars` and `choose_calendar` answer an empty name for a read calendar that is not `all`. The pages (browser) are unchanged. The planner itself counts every calendar, so where it lays a block can still tell that a time is taken.

## 7. The interface other apps deliver through

One small API, a **door** in the base's sense (`BaseAppOptions.Doors`, `new ApiDoor("/api/v1", ctx => CheckAppKey(ctx), maxBodyBytes: 64 << 10)`): bearer key, no cookie, no `Origin`, no `X-Base`. Check: SHA-256 of the key compared in constant time with `app_key.key_hash` (looked up by a key id prefix `ck_<id>.<secret>`), `enabled`, rate limit 120/min per key, wrong keys 10/min per address. The key is made in Settings, *Access for other apps*, by the **person** it delivers for (shown once; their own row in `app_key`); the app identity and the person come from the key, never from a request field.

| Call | Does |
|---|---|
| `PUT /api/v1/dates/{ref}` | a fixed date `{title, start, end?, allDay?}` shown in the views, **only in the app, never written to Google** (`origin='app'`, `readonly=true`); exams, hand-in dates |
| `DELETE /api/v1/dates/{ref}` | removes it |

**What an app can never do:** read anything of the plan, calendars or the other person; see Google, tokens or the AI; write into Google; touch a date that did not come from the same app. An app delivers dates only: tasks of other apps go to To-Do (the task paths of 0.x are gone). Calls are audited as a count per app and day, no content. The base's rule on doors applies: the base's own paths cannot be a door (SEC-07).

### 7.1 To-Do (the other way: Calendar calls To-Do)

To-Do owns the tasks, Calendar owns their time. Calendar reads To-Do's door `GET /api/v1/plannable` and reports with `PUT /api/v1/items/{id}/{occurrence|-}/progress` (To-Do's ARCHITECTURE, section 9).

- **The key** is the base's: the administrator connects at `/settings/connect` as "Another app" with the scope `plan`; the key goes only to that connection's own address (`TodoClient`, no redirect, 20 s limit). Without such a connection nothing is sent and the copy is removed.
- **The copy** (`todo_item`, migrations 016 and 038): every open item of each person who signs in through the hub (`users.hub_sub`), with title, due day and time, minutes (30 when none), part size, splittable, not-before and priority; `todo_cursor` keeps To-Do's cursor and the origin. A page and the planner read only the person's rows (DATA-03).
- **The worker** (`TodoSyncWorker`): every 5 minutes and after a change (a plan, a move, a delete, a tick). A full read (no cursor, a changed origin, `410`) replaces the copy, a read since the cursor changes what it names. A failure keeps the copy and logs a fixed code only. A changed copy marks the plan dirty.
- **To-Do blocks.** The planner lays the copy's items like it laid its own tasks (same rules; "overdue" as before; done blocks count against the minutes, skipped ones move the item up). A block is an entry of origin `task` with `todo_item_id` and `todo_occurrence`. At the next read it goes when the item is done, dropped, deleted, has another occurrence or was ticked here, also when the person placed it; a repeating task (occurrence = its due day) is never laid before that day, an overdue one at once; when only its due day or not-before moved, the blocks the planner placed go and are laid again, placed ones stay. That removal is a run of the planner (Changes, undo).
- **The window of a To-Do block** has the task's name as its title, Done and Skip, day and times (saving pins it), "Open in To-Do", delete (the block leaves the plan, that day is not laid again) and save. `move_entry`, the page and the attachments refuse anything else (`todo.block_fixed`). Blocks of the former own tasks keep the full window.
- **The slot** is told as `planned` with start and end for the next block of each item, again only when it changed (`todo_slot`), and without times when it goes. What could not be told is told in the next round.
- **The tick** (`TodoTicks`): from a block (`set_block_state`, the sheet, the undo of a change) and from the chip in the all-day row (`/todo/tick`, a form to this server). To-Do is asked first: `done`, or `undone`; when it cannot be reached (or says `409 item.changed`) nothing changes here, a toast says so, and there is no queue. A part of a splittable item ticks the item only when the done parts cover its minutes. A tick is kept in `todo_tick` (the chip stays, filled) for 35 days; an item that is open again in To-Do loses it and its blocks are planned again.
- **Where it opens:** the title of a chip leads to `<origin>/items/<id>`. A block opens its sheet (Done, Skip), which has "Open in To-Do".
- **"As a task" on the new-entry sheet** (`SendAsTask`): `POST /api/v1/items` with `{sub, ref, title, dueOn, dueTime, note}`; no entry is made. The answers become fixed codes (`todo.off`, `todo.invalid`, `todo.taken`, `todo.refused`, `todo.unreachable`), never To-Do's words.
- **The former own tasks** (migrations 006 and 008: `area`, `task`, `task_import`, `task_proposal`, `entry.task_id`) are gone from the code; **the tables and their rows stay** in the database (nothing is dropped or deleted). Their blocks are laid no more.


## 8. The pages (content only, phone first)

The places (SHELL-01) are **Calendar**, **Routines** and **Changes**; Settings is the foot place. On a computer every page but the calendar shows its name as a heading; the actions are base's `ActionBar` (the dock on a computer, the top bar and ⋮ on a phone). All pages work without script (PAGE-01).

- **Calendar (`/?view=day|3day|week|month|year|agenda&date=yyyy-MM-dd[&family=1]`, default day; a wrong value falls back).** One page (`Pages/Calendar/ViewsPage.cs`; the address, the steps and the date words are pure code in `CalendarViews.cs`). Bar (base's `CalendarBar`): Today, back and forward (by the view), the date (opens `/date`, base's date picker in a small dialog), the search, the view menu with "Show the family" and the person's switches "Weekend" and "Done blocks" (and, in the days view, "2 days" to "7 days"; each is a post that saves and comes back). Below 900 px the bar stands in the top bar (`InTopBar`): the date (in the week view "KW 52") opens a sheet with the small month and "Today", the view opens a sheet with the views, the switches, the search and the calendar list; a swipe goes back and on. The search stands in that sheet, not in the page's actions (the pill of a wide screen holds no key for it). The days view keeps the address `view=3day` and is named after its number. Without the weekend the week shows Monday to Friday and still steps a week; "Today" on a weekend leads to the coming week and says so. Hidden done and skipped blocks are left out of day, days, week, month and schedule (the menu says how many); hints, planner and widgets are not touched. Day is base's `DayRail` (no head of its own: the bar names the day), days and Week its `WeekGrid`, both with the all-day row (To-Do items due that day, fixed dates, birthdays, all-day entries); a block says done, skipped or busy (family) and carries a spark when the planner laid it; the hours are the person's day window, widened for entries outside it. Month is `MonthGrid` with coloured chips and "+n", Year is `YearMonths` (days with entries have a dot; its own read `ReadYearDays`, because `ReadEntries` reads at most 42 days), Schedule is `Agenda`; base's `Pager` loads the next 14 days by itself near the end (`Pages/Calendar/SchedulePart.cs`, `/schedule/rows`), a stretch with nothing on it stops the loading and keeps the plain link; without script the link leads on (`n`). The Day view shows the hints of the plan as chips; the views of days show the notices of edits Google replaced. An entry link carries the view as `from`, so a save or delete returns there. Actions: New entry, Quick entry (`/words`), Plan again. `/day`, `/week` and `/month` redirect here.
- **The entry window** (`/entries/new`, `/entries/{id}`, `?copy=`; `Pages/Day/EntrySheet.cs`, `EntryPages.cs`; the draft "rows to fold open" the owner chose on 22 Dec). Title; day, from and to in one line, then "all day" and "several days" as lines with a switch (only then the last day shows and counts), base's `WhenRow`: with script the end follows the start and past midnight the last day follows, without it the server names what is wrong; then one row each (base's `FoldRow`, closed it says its value in words): calendar, reminders, repeat, place, note, colour and availability, kind. Two columns from 900 px. A row with a mistake is open; a refused save keeps everything typed. The times are typed ("1830" is read as 18:30). On a page the card's title is the only heading shown. A title may be a whole line ("Dentist Fri 3 pm"): "Read the line" in the foot fills the fields, and Save reads it while the fields are untouched. A filled place has "Route": `https://www.google.com/maps/dir/?api=1&destination=...` in a new tab without referrer; nothing of it is loaded in the page. An entry that cannot be changed has the entry's name as the card's title and the same content in fixed rows (`FoldRow.Fixed`), with the one sentence why.
- **The small window** (`/entries/quick?day=&at=`; `QuickPage.cs`): title with the cursor, day and times with their two switches, the calendar when there is more than one. One hour long, or up to the next timed entry of that day. "More" posts what was typed to the whole window; Enter saves.
- **Questions are asked at saving, never before** (`ChangeQuestion.cs`, a small dialog; without script a page in between; the values travel as hidden fields and are checked again). A changed date of a series: this one, this and all following, all; a changed repeat leaves "this one" out, another calendar "following", each with one sentence; with only one possible answer there is no radio button, just the sentence "This changes all dates of the series"; nothing changed: no question and nothing is written. Guests: "tell" or "quietly", only when title, time, place or repeat differ; both questions stand in one dialog. A delete of a single entry without guests is done at once with Undo; else the same dialog with red buttons.
- **View choices** (migrations 032 and 034, `view_settings`, one row per person): weekend drawn in the week, days of the days view (2 to 7), done and skipped blocks drawn, routine blocks, task blocks and the family's times drawn. `ReadViewSetup` reads them with the plan settings and what the calendar list holds in one trip; no row means weekend on, 3 days, done, routines and tasks shown, family not.
- **Side menu** (a wide screen; base's `SideSlot`): base's `MiniMonth` (the shown day, days or week marked, dots on the days that hold something drawn other than a routine, as in the year view, a day leads to that day in the present view; its arrows turn the month only, `m=yyyy-MM`) and base's `CalendarList` (`Pages/Calendar/SideCalendars.cs`): one group for each Google account (today one, named by its address), one "From this app" ("Plan", the AI's calendar, the person's further calendars, each feed, app source and the birthdays, routines, tasks, the family). A tick posts `/calendars/shown` and saves at once (`google_calendar.shown`, `fixed_source.shown`, `view_settings`); a mark says a calendar is no longer read; last line to the settings.
- **Drawn or not** is one rule in SQL (`EntryStore.ShownSql`): a routine or task block follows its own tick, a fixed date that of its source, anything else its calendar's. Only the views, the small month, the search and the widgets ask it; planner, hints, free time and tools see everything. **Colours** are one function (`CalendarColours.OfSource`, `OfCalendar`) for the box and the blocks.
- **The owner's first look (24 Dec)** (branch `build/feedback-1`). Month (`ViewsPage.Chip`): a shorter entry has its time (a To-Do item with a due time too); all-day entries and those from 24 hours on are bars (a shorter one past midnight stands on its first day) (`Span` = the entry's id and first day, `Rail.SpanKey`). Stripe (`CalendarColours.Edge`): only when the entry's own colour differs from its calendar's (the list's colour). All-day row: one bar over its days (`Span`, square where it goes on beyond the view); days and week hold a few lines and "+n" leads to the day (the day view shows all). Clash (`Clashes.Find`, pure): a block the person may change that lies on another busy timed entry shows base's sign (`TimeBlock.Alert`) and the same line in its window; of two blocks the planner's, else the later one; hidden family titles are never named. Dots of year and small month: up to three colours of a day (`ReadYearDays.Colours`, the order of the first entry; the same rows and filters as before plus the colour columns, no more trips; the rule of a repeat is expanded in C#, so the colours are counted there, not by SQL). Overview: the rows loaded later go into the card that stands (base's `Agenda.After`). From 1280 px two panes (base's `SplitView` with `Narrow`): a narrow list, the chosen entry (`&sel=`, `&on=`; none: the next one from now) as the window's read rows (`EntryRead`) with Edit and Delete; below 1280 px the list as before. Both lists are in the page. A click in the list loads the page (base swaps parts on form posts only); the list keeps its place through choosing, saving and deleting (`Pager.Keep`, named `agenda:<date>`), "Today" begins at the top. The calendar list's row menu (base's `CalendarRow.Menu`): "Show only this one" (`/calendars/only`, `ShowOnly` in one transaction, Undo posts the former ticks as a short mask), "Change colour" and "Settings" (both the calendar's page).
- **Tap and drag** (base's `SlotHref` and `BlockMove`, mouse or pen on a wide screen): a tap on an empty time of day, days or week opens `/entries/quick?day=&at=` (only who may add). A block is dragged or stretched only where the sheet could change it (`Moves.May`: own, not read only, timed, on one day; a routine's block is pinned by it). `POST /entries/move` checks the times the person saw, asks first for a series or guests (`Pages/Day/MoveQuestion.cs`: this one, this and following, all; inform or silent), writes through the same services as the sheet, and the toast's Undo posts `/entries/move/undo`, which takes the journal rows back through `UndoChange`. A refused drag says why.
- **Routines (`/plan`, `?w=` a date of the week).** A week: a row per routine with a sign per day (base `DayMarks`), "d of t", the reason and the free place under a routine that does not fit, paused ones pale and last with "Resume". A tap ticks; rows and the grid are swapped in place (`/plan/act` also takes the Undo of each). A row opens the window (`/routines/new`, `/routines/{id}`): name, foldable rows, the last four weeks, delete (no question, the Undo brings everything back), pause, cancel, save. Old addresses (`?view`, `?filter`) lead here. To-do items that did not fit stand under the grid.
- **Changes.** From 1200 px in two columns (by time, parted between two days, so a phone reads as before; a single day is parted between its cards). Newest first: one card per plan run with "who/what started it" (you, the morning run, a new date, the AI, another app), the time, how many changes, the reason lines, and **Take back** for the run; open a card for each block (before and after); AI cards show the reason in words. Runs already taken back are greyed with "taken back" and what could not be.
- **Settings** (base's areas menu, decision 859; `/settings` is the list, a wide screen goes on to the first area). Every area saves at once where it holds plain choices; without script the form keeps its button. The app's areas, then the base's (account, appearance, notifications, AI):
  - **Google and calendars** (`/settings/google`, also the calendar pages `/settings/calendars/...`): connect or disconnect, sync now, the calendars (each: read, shown, colour, what the AI may see, what the family sees; a calendar of the person's own also has its name and keeps a Save button, since renaming writes to Google), another calendar. Google sends the person back here; `/settings?outside=...` leads on.
  - **Fixed dates** (`/settings/fixed`): subscription links and birthdays (low rows) side by side; "Add a link" and "Add a birthday" are page actions that open a dialog (`/settings/fixed/links/new`, `/settings/fixed/birthdays/new`).
  - **Time and day** (`/settings/day`): four small forms, two by two on a wide screen: day window and zone, daily limit and days ahead, buffer around dates, buffer around appointments away. Each sends only its fields; what is left out stays.
  - **AI** (base's area; our tab `/settings/ai-calendar` stands first): the calendar the AI may write into.
  - Installation, people and connections are the base's administration.

### 8.1 Search (decision 398)

The calendar is a source of base's search (`Logic/Search/CalendarSearch.cs`, `ISearchSource` id `calendar`) and has a page `/search?q=` (the entries as base's table over the width, routines and birthdays beside them), reached from the calendar (a computer: the button of base's calendar bar; a phone: "Search" in the view sheet). Hits: routines, birthdays (once, at the next date), and the entries of `SearchEntries` (the person's own and the calendars they read; title, place, note; `%` and `_` are letters). A hit leads to the day (a repeat: its next date) or the routine. Everything is read through the app's services as the person, so nothing of another person is found; the family's shared times have no words. The app has no desk, so base's search panel does not exist here and a hub does not ask an app for hits (base gap).

### 8.2 Widgets (SHELL-04)

`Pages/Widgets/CalendarWidgets.cs`, declared in `BaseAppOptions.Widgets` (so `/api/about` tells a hub): "Today" 2x1 (the date and the next entries of today), "Next appointment" 1x1 (the next timed entry of 14 days that is not a planner block: time, title, in how long), "Day plan" 2x2 (today, done marked, running marked, "+n more"). Each reads the person's own entries through the services as the person who looks; a lost Google connection is said in the tile.

### 8.3 Notices (decision 399)

`Logic/Notices/DayNotices.cs`, run by the planning round after the plans, sends through base's `Notifier`: kind `lost` (an edit lost or replaced at Google, once for each notice, migration 039, opens "Changes"), kind `day` (from the start of the person's day, 07:00 at first, to noon local time, one line about what the day holds, link to the day, nothing on an empty day), kind `unfit` (the plan of today leaves a routine out; at most one a day, inside the `day` notice when they come together), kind `google` (the connection needs reconnecting; once until it is back). What was told stands in `day_notice`, so a restart sends nothing twice. Base has no per-kind switch: a person switches the phone push per device and sets quiet hours (base gap). The person page `/people/{id}` has a card (`IPersonCard`): Google connected yes or no, how many calendars are shared.

## 9. What is tested, and what only the owner can check

**Automated** (TEST-01: what protects, pure logic; DB tests against a real PostgreSQL, each in its own schema):

- **Planner:** the table of 4.8; property tests: no block overlaps a busy fixed date or its buffer; the daily limit holds; pinned entries unchanged; same input twice → same output; undo then redo returns to the same state.
- **Who sees what:** a person cannot read or change the other's rows by guessing an id (`HttpTests`-style over every endpoint); the cross-person read respects `shared_with_family` and `family_visibility`; `AiContext.Build` leaks no string from a `none`/`busy` calendar, no description, attendee, id or token; keys of other apps can only touch their own `source_app` rows.
- **Google client against a stand-in:** a small fake Google (a few endpoints in a test host: `/token`, `/revoke`, `calendarList`, `calendars.insert/delete`, `events.list/insert/update/delete` with ETags, sync tokens, `410`, `429`, `5xx`) that:
  - returns a scope set; the app refuses a too-wide or missing scope;
  - refuses every write to a calendar other than the one it "created" (so the **single write path** and the `outbox` check are tested, not trusted);
  - tests incremental sync (create/update/delete from the phone), a `410` that wipes only `origin='google'`, a conflict (Google wins and the lost values are recorded), a pending outbox through an outage and back, token refresh with parallel callers, `invalid_grant` → `needs_reconnect`, disconnect → revoke called, tokens null, `delete own calendar` option;
  - a test that **no token or secret appears** in any log line, audit row or API answer (the stand-in issues a recognisable token and the test searches everything).
- **Doors and keys:** wrong key 401, key of another person, rate limits, size limit, idempotent `PUT`.
- **Migrations:** the base's own tests plus one that every `NNN_*.sql` of this app applies on an empty database and in order.
- **Rulebook:** `RuleFileTests` from the base (no private strings in the repository: all examples are made up).

**Only with a real Google account, by the owner himself** (no session ever signs in; the sessions can prepare a checklist):

1. Creating the one project in the console, whether it can be published "in production, not verified" for use by **both** accounts (the known risk of 2.4), the real names of its menus, and which sensitivity class and warning screen the three scopes cause.
2. That the three scopes are accepted on the real consent screen and that `calendars.insert` works with `calendar.app.created`; that a **write into a read calendar is refused** by Google (the unconfirmed point 1 of 2.1); that renaming the own calendar is allowed.
3. That the own calendar appears on the **phones** of both people (API-created secondary calendars should be visible in the phone's calendar app if the account shows it; Google's pages we read do not say, **unconfirmed**), and the colour and the **time within a minute** of a write.
4. A refresh token surviving more than 7 days (the mode choice proven), and what happens on password change and on revoking in the Google account.
5. An edit made on the phone coming back within the polling interval; deleting an event on the phone; a recurring event of a read calendar expanded correctly; summer-time days.
6. Whether Google refuses `If-Match` or accepts it; the real sync-token behaviour after a calendar's sharing changes (`410`).
7. The real hub AI gateway (its own doc says the Codex bridge is unverified): the first AI call and the budget warning.

## 10. Milestone 1 in detail

**Goal (from the scope):** two people sign in; each connects Google, chooses calendars, gets an own calendar; day and week view; what is entered here appears at Google within a minute; changes in the own calendar at Google appear here.

**Start from the base** (the orchestrator decides when): `scripts/new-app.sh calendar ../calendar --accent <hue>`; the app's id `calendar`, roles `admin`/`member`; `Describe` with name, icon (`calendar` from the icon file; if missing it is a base addition), accent.

**Migrations:** `010_google.sql`, `011_entries.sql` (1.1 and 1.2 in full), plus a first part of `013_routines.sql` is **not** included: `plan_settings` is created in `012_plan_settings.sql` with only `zone`, `day_start`, `day_end` (the columns of later milestones come with their migrations; no unused columns).

**Endpoints** (all under the session and `X-Base`; every statement names `user_id`):

| Method and path | Does |
|---|---|
| `GET /api/google/status` | `{connected, account, status, statusReason, lastOkAt, scopes, clientSet}` (`clientSet`: the admin has entered the client) |
| `PUT /api/google/client` | **admin only:** save the installation's client id and secret (secret write-only, read as `{set:true}`, never returned) |
| `POST /api/google/connect` | returns the Google authorization URL (the page navigates there) |
| `GET /google/callback` (outside `/api`, see DECISIONS.md) | the return from Google; redirects to Settings with a result code |
| `POST /api/google/disconnect` | `{deleteOwnCalendar: bool}`; revoke, forget |
| `GET /api/calendars` | the person's calendars: id, summary, role, chosen, `ai_visibility`, isOwn |
| `PUT /api/calendars/{id}` | `{chosen, aiVisibility, sharedWithFamily, familyVisibility}` (own calendar: chosen fixed) |
| `POST /api/calendars/refresh` | re-read `calendarList` |
| `GET /api/entries?from=&to=&scope=me|family` | entries of the range (cursor paged by `starts_at,id`; day and week views ask for a range, at most 42 days) with `pending` flags |
| `POST /api/entries` | add a `hand` entry in the own calendar `{title,start,end,allDay,busy,note}` |
| `PATCH /api/entries/{id}` / `DELETE /api/entries/{id}` | edit/delete; only entries of the own calendar (`readonly` → 409 `read_only`); pins it |
| `POST /api/sync` | **Sync now** for the person |
| `GET /api/settings/plan` / `PUT` | zone, day window (the zone drives all display) |

**Worker:** `GoogleSyncWorker` (10 s tick; per person `GetCalendarsDue`, outbox drain, incremental sync with the intervals of 3.4); `GoogleTokenPurge` (stale `google_oauth_flow`). Both stop cleanly and survive restarts (state lives in tables, no in-memory truth).

**Tests of milestone 1:** the fake Google (section 9) with flows: connect → calendars listed → choose → own calendar created once (including a lost-database re-run finding the marker) → write appears in fake within the tick → an edit in the fake comes back → conflict → outage → `410` → disconnect; scope check; token never leaks; two people cannot see each other's rows; `entry` rows of read calendars cannot reach `outbox`; the day/week range query and time zones around a summer-time change.

**How it is checked by running** (TEST-02): start the app with `docker compose up -d --build`, run the fake Google as a second container or process in the test profile (the real Google is **never** used by a session); in the browser at 375 px and wide, light and dark: connect (against the fake, whose consent page is a plain form), tick calendars, add an entry (it shows "waiting" then "synced"), edit it in the fake's own simple event list and see it return, switch the fake to "down" and see the banner and the waiting marks, switch it back, disconnect. Report plainly what was not checked: the real consent screen and real Google.

**Order inside the milestone:** (a) base start, migrations, settings and the Google client against the fake (connect, calendars, own calendar); (b) entries, outbox, writer and the day view; (c) incremental sync, conflicts and the week view; (d) disconnect, outage handling, health signals; (e) the owner's real trial.

## 11. Open points: decided by the orchestrator (2026-11-25)

| # | Point | Decision |
|---|---|---|
| 1 | One Google project or one per person | **One for the installation**, published "in production, not verified", entered once by the admin; never Testing. The one known risk is in 2.4 |
| 2 | `calendar.events.readonly` reads all calendars of the account | Accepted; said plainly on the connect page (2.3) |
| 3 | Polling or push | Polling in 1.0 (own about 60 s, read 5 min, both backing off when nothing changes and on quota answers); push channels went to `IDEAS.md` |
| 4 | Conflict rule | Google wins; the lost values are recorded and **shown once** to the person (a one-time notice on the Changes page, then kept in the run's history) |
| 5 | Own calendar on disconnect | Ask in the dialog, default keep |
| 6 | Cache of read events | Yes, for ticked calendars only; deleted on un-ticking and on disconnect; never in logs; the backup text says backups contain them. What a person sees of the other person's calendars is "busy" intervals without titles unless the other opened more (1.7) |
| 7 | Fixed dates as entries without a calendar | Yes |
| 8 | Notes and area names never go to Google | Yes |
| 9 | One zone per person, default `Europe/Berlin` | Yes |
| 10 | Background work stays in the app | Yes |
| 11 | AI built against the gateway's stand-in, off by default | Yes |
| 12 | The second person is `member`, sees no admin pages; their own settings (Google, planning, AI, keys) are theirs | Yes |
| 13 | PKCE and the redirect address | Settled by the first real trial |
| 14 | Calendar name "Plan" and the description marker | As written |

## 12. Sources read (2026-11-25)

- Calendar API scopes: https://developers.google.com/workspace/calendar/api/auth
- Sync, push, quota, errors, `calendars.insert`, `calendars.delete`, `events`, `events.list`, `calendarList`: https://developers.google.com/workspace/calendar/api/guides/sync, `.../guides/push`, `.../guides/quota`, `.../guides/errors`, `.../v3/reference/calendars/insert`, `.../calendars/delete`, `.../events`, `.../events/list`, `.../calendarList`
- OAuth: https://developers.google.com/identity/protocols/oauth2, https://developers.google.com/identity/protocols/oauth2/web-server, https://developers.google.com/identity/protocols/oauth2/policies
- Console and limits: https://support.google.com/cloud/answer/15549945 (audience, test users), https://support.google.com/cloud/answer/15549257 (clients, redirect rules), https://support.google.com/cloud/answer/7454865 (unverified apps)
- Base: `README.md`, `docs/RULES.md`, `docs/CONTRACT.md` (version 0.3.4); hub: `docs/AI-GATEWAY.md` in the JulOS repository.

Parts of the Google research were done through page-reading helpers whose summaries of long pages may be lossy; the points marked **unconfirmed** above are the ones no page stated in so many words. **Not checked at all:** the console's real menu wording, the sensitivity class of the scopes, anything that needs a signed-in Google account.

## 13. Several Google accounts (`035_accounts.sql`)

A person connects up to five (`GoogleStore.MaxAccounts`; base's `MaxAccounts`, decision 912). Each account is read, written, shown, broken and disconnected by itself.

**Data.** `google_calendar.account_id` says which account a row is read and written through; one row per person, account and Google calendar. `google_account` keeps what is about one account (list read last, the app's calendars kept at a disconnect), `google_state` what is about the person (`active_until`, `own_left`). The update gives every row the person's one account; rows left without a connection keep a null account until a connect lists them.

**No token crosses accounts.** `GoogleAccess` takes an `AccountKey`, which comes from the calendar's row or the person's own list of accounts, never from a request. A number a page posts is looked up among the person's rows first.

**Rounds.** The worker runs each account's round by itself (at most eight at once) under a lock of that account: its waiting writes, then removals, its calendar list, its due calendars. A broken or slow account holds up no other. Changes of calendar rows take the person's lock after the account's.

**One calendar seen twice.** Read through one account: the one the person picked, else owner before writer before reader, else the default account; a working one before a broken one; a calendar the app made stays with the account that made it. The row that holds it (id, entries, the person's choices) stays; only its account changes (`GoogleStore.SettleAsync`). While a calendar the app made is on its way back after a disconnect, its account's row is that calendar again, also when the other account read it meanwhile; its kept entries replace those read-only copies in one transaction. A read that was overtaken by a change of account saves nothing. The other rows are `twin`: never read, never shown, empty; the settings say "Schon über … da" with "Hier lesen". **Through another account both AI switches are off**, also on a new or reconnected account and on a newly made "Plan": nothing is freed by itself. The AI's own calendar is the one the person made for it.

**A move between accounts** (app calendars only; Google's "move" works within one account). The entry's write makes it in the new calendar first. Only when that succeeded is the old event noted in `google_removal`, which the old account's round removes (`GoogleWriter.RemoveAsync`); until then reading the old calendar ignores that event. So a broken target leaves the event where it was, and a broken source never holds up or doubles the entry. With guests the person is asked first, as for a delete; the AI never moves such an entry.

**While the new account cannot take a moved entry** (broken, disconnected, or the write keeps failing): a change is written to the event it left, too (`GoogleWriter.FollowAsync`, once per version of the entry), so that one never stands at an old time and there is still one event; a delete removes it at once; the delete for the other calendar stays queued and finds nothing there if nothing was made.

**The app's own calendars.** "Plan" is made in the default account; a further calendar or the AI's in the account the person chooses. Disconnecting an account keeps its app calendars' entries and remembers their ids, as disconnecting the only account always did; a reconnect of the same account takes them back under the same row ids. When "Plan" left with an account while others stay, nothing is made by itself: the settings ask, with one button.

With several accounts the notices of the calendar page and the lines of the Changes page name the account. "Make the own calendar here" reads that account's list first (a kept "Plan" is taken back) and makes nothing without it.

**Disconnect** is one account: the app's part runs in the base's transaction too (`OnDisconnect`), so a connection ended any other way (client removed, the hub's order) forgets the same. The AI's tool takes the exact address when there are several.
