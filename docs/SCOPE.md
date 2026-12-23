# Scope: what we build now

One page, to keep us on track. **This file says what we build and wins whenever a wish and this page disagree.** A new idea goes into [IDEAS.md](IDEAS.md). Asked from the owner one by one on 2026-11-25; his answers are at the end.

Status: **agreed with the owner on 2026-11-25 (he read the six milestones and the proposals and said yes). Nothing is built.** The next step is the design in `docs/ARCHITECTURE.md`; no feature code before it.

## What the owner wants

A realistic plan of the day: regular things such as a walk and breaks written into the calendar so they actually happen, and one management of tasks from every area of life instead of one overfull list, where the AI can plan together with the owner.

## What this app is

`calendar` is the plan of the day. It knows the fixed dates of the family, the things the owner wants to do regularly (a walk, breaks, training) and the tasks that come from every area of his life, and it lays them into the free time as realistic blocks. It writes them into **a calendar of its own** at Google, so the plan is on the phone where he already looks, and shows the same plan in its own day and week view.

## Goal

**Every morning my day is already planned realistically: the family's dates, my walk, my breaks and the next steps of what I am working on have their place, in my Google calendar and in the app. I change it by saying or tapping what I want, the AI moves the rest, and nothing in the family's own calendars is ever touched.**

## Version 1.0

One milestone is open at a time. Each ends in something the owner can open.

| # | Milestone | Done when |
|---|---|---|
| 1 | **Core: two people, Google, the own calendar, day and week** | The owner and a second person sign in (through the hub or with an account of the app). Each connects Google himself or herself: the app lists the calendars, each person chooses which ones it reads, and it creates one calendar of its own per person. Day and week view on the phone and wide, with the read calendars shown and the own calendar editable. What is entered here appears at Google within a minute, and what is changed in the own calendar at Google appears here. |
| 2 | **Fixed dates of everyday life** | Subscription links (waste collection, public and school holidays) and a list of birthdays show up as dates. They are read, never copied into Google. |
| 3 | **Things I want to do: routines as blocks** | A routine says what, how long, how often and when it fits (a walk of 30 minutes every day between 12 and 18, a break after 90 minutes of work, training three times a week). The app lays them into the free time of each day, keeps a buffer around fixed dates and a limit of planned hours per day, and moves them when a date comes in. A block can be marked done, moved or skipped; skipped ones are not silently dropped but counted. |
| 4 | **Tasks from every area** | A small inbox of tasks with a duration, an area and, if there is one, a date it is due. The owner's Google Tasks can be read in once (read only) and are sorted into areas with the AI's help; he confirms the sorting. Tasks are planned into blocks like routines. Other apps of the family deliver tasks and dates through one small interface (first: `notes` with exams and hand-in dates, later `receipts`, `life`, `pantry`, `renovate`); until an app exists, its area is just a label here. |
| 5 | **The AI plans with me** | In words: "dentist next Tuesday at 3, one hour" becomes an entry. Once a week a plan for the week; every morning the plan of the day. Overlaps between the two people's calendars and missing buffers are pointed out. **The AI enters into the own calendar by itself**, every change it made is listed with its reason, and one tap takes a change or a whole planning run back. Through the hub's AI access, with a daily limit per person. |
| 6 | **The morning overview and the hub** | A short overview of the day from all sources, at the top of the app and as a notice through the hub once the hub offers that to apps. The app opens inside the hub's window and describes itself (`/api/about`). |

### Done for 1.0 when all of this works, on the phone and wide

1. I open the app or my Google calendar in the morning and the day is planned, with my walk and my breaks in it.
2. A new date of the family pushes my blocks aside by itself, and I see what moved.
3. I say or type what I want to add, and it has a place.
4. My old Google Tasks are sorted into areas and the first ones have a time.
5. The second person has their own plan and sees only what is theirs and what is shared.
6. Nothing in our existing calendars was changed by the app, ever.

## Rules that are special to this app

They come on top of the rulebook of the base and the working rules in [CLAUDE.md](../CLAUDE.md).

1. **Read everything chosen, write only the own calendar.** (Changed 22 Dec: also the Google calendars the person owns, DECISIONS "writing the person's own Google calendars".) The Google permission asked for is the smallest that allows exactly that; the design names it and proves it against Google's documentation.
2. **Each person connects his or her own Google account**, sees only his or her own connection, and can disconnect it at once, which deletes the stored token. Tokens are encrypted at rest and never logged.
3. **What the AI is shown is chosen per calendar** (everything, only "busy", or nothing). A calendar is not sent to the AI until its owner said so.
4. **Every change of the AI can be taken back,** and the app never deletes an entry the person made by hand.
5. **Realistic beats full.** A plan keeps buffers and a daily limit; the app says "this does not fit this week" instead of stacking blocks.
6. **Nothing private in the repository:** no real calendar name, event, address or account, also not in tests and pictures.

## Out of scope for 1.0

Replacing Google Calendar, invitations and guests, other providers (Apple, Outlook, CalDAV), travel times from a map service (a fixed buffer per kind of date instead), reminders of its own (the phone's calendar app reminds for the own calendar), shared editing of one entry by two people at once, the area apps themselves (`renovate`, `pantry`, `wishlist`, `life`, `home`, `piano` are projects of their own), more than two people.

## Open questions: decided (orchestrator, 2026-11-25; the owner accepted the proposals with the scope)

1. **Tasks: an inbox here or the app `todo`?** Decided: a small inbox here in 1.0; it moves to `todo` when that app exists. **Hand-over agreed with todo (2026-11-27, in scope since 2026-11-29):** todo becomes the place of the tasks for the whole family: the inbox, areas, the Google Tasks read-in (read continuously there), sorting proposals and the door `/api/v1/tasks` for other apps. calendar keeps the planning state (the blocks, `minutes_done`, `skip_count`, when it was last planned) and its door `/api/v1/dates`; it reads the open tasks of its own people from todo (`GET /api/v1/plannable`, people matched by the hub's subject) and reports progress back (`PUT .../progress`); without todo it plans what it last read. Then `tasks.readonly` leaves calendar's Google scopes and calendar's own inbox, import and task door go. The interface is drafted in todo's ARCHITECTURE.md section 9 and corrected by calendar before anything is built; the move is one planned step (export of calendar's tasks into todo) when todo is live.
2. **One own calendar or several?** Decided: one per person, colours per kind inside the app.
3. **Which of the second person's calendars does the owner's plan see?** Decided: only the ones that person shares for it, as "busy" intervals without titles unless they open more.
4. **Where does Google's connection get its client from?** Decided: **one Google project for the installation**, made once by the owner, published "in production, not verified" (never Testing mode), client id and secret entered once in the installation settings (admin only, encrypted, never shown again). Each person connects her or his own account through it. Known risk: if the console ties a private project to the creating account, the first real trial shows it ([ARCHITECTURE.md](ARCHITECTURE.md) 2.4).

## Decisions of the owner (2026-11-25, asked one by one)

- `calendar` is planned first among the new apps; every area of life becomes an app of its own.
- **Google:** read the family's calendars, write only into a calendar of its own.
- **AI:** may enter into the own calendar by itself; wanted first: entering in words, planning the week, overlaps and buffers, the overview of the day.
- **Where to look:** both, the own view in the app and the own Google calendar.
- **People:** the owner and a second person.
- **Sources in 1.0:** fixed dates of everyday life, `notes`, receipts, `life` and the pantry (the last three through the interface, as those apps come).
- **What it is for:** time blocks for regular things so the day is realistic, and an end to the overfull task list: every area gets a management of its own in which the AI plans with the owner.
