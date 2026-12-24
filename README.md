# Calendar

**Your day, planned for you: your dates, your walk, your breaks and your tasks, in your Google calendar.**
Calendar reads the calendars of your family and writes a realistic plan of the day into a calendar of its own, so the things you want to do actually happen. It runs on your own server.

![The day on a wide screen: the timeline with the dates of the day, the "+ New" button and the places on the left](docs/screenshots/day-wide-light.png)

## What it does

- **Works with your Google calendar.** It reads the calendars you choose and writes its plan into one calendar of its own, so you see everything in the Google app you already use. Your other calendars are only read, never changed.
- **The dates that are always there.** Rubbish collection, public and school holidays and birthdays come in by themselves, each in its own colour.
- **Routines that find their place.** A walk every day, training three times a week, a break after a long stretch of meetings: Calendar puts them where they fit and tells you what did not fit.
- **Your tasks next to your dates.** With the family's To-Do app connected, its open tasks are laid as time blocks, the ones due on a day show on that day, one tap away in To-Do, and a tick here counts there. A line typed without a time can go to To-Do as a task instead.
- **Your days at a glance.** A schedule of what is coming, a month with the titles in it, a week and a day with a line for now, on the phone as well as on a wide screen. Day and week add hints: two things at the same time, too little time between dates, what did not fit.
- **Entries the way you know them.** Repeat an entry every week or month, add a place, a note and a colour, and get a reminder on your phone. Type "Dentist Fri 3 pm" in one line and the fields fill themselves.
- **Just say it.** Type a sentence like "dentist on Friday at 3" and Calendar proposes the entry; nothing happens until you confirm. (Optional, with the AI of the family's hub.)
- **For two.** Each person signs in with their own account and connects their own Google calendar.

<p>
  <img src="docs/screenshots/week-wide-light.png" alt="The week: seven days with their dates and today marked" width="49%">
  <img src="docs/screenshots/settings-wide-light.png" alt="The settings: one page with the personal and administration sections, the Google card and the time of the day" width="49%">
</p>
<p align="center">
  <img src="docs/screenshots/day-phone-dark.png" alt="The day on a phone, dark: the timeline and the bar with Overview, Day, Week, Month and More" width="24%">
  &nbsp;
  <img src="docs/screenshots/month-phone-light.png" alt="The month on a phone: the titles of the entries in the days" width="24%">
</p>

## Install

You need Docker with Compose, a public address with HTTPS for the app (Google requires it), and a Google project of your own, which takes about 15 minutes once: [docs/FIRST-RUN.md](docs/FIRST-RUN.md) walks you through it.

In the folder of this repository:

```bash
docker compose up -d --build
```

```bash
docker compose logs app
```

Open the app, enter the setup code from the log and create the first account (password, authenticator app, recovery codes). Then enter the Google client in the settings and connect your calendar. There is nothing to configure in files: the settings live in the app. Behind your reverse proxy, set its address in the app (Settings, Installation, trusted proxies).

**Update:** get the new version of the repository and run `docker compose up -d --build` again; the database is brought up to date at the start.

**Backup:** everything worth keeping is in the two volumes `data` (the server's key file) and `db` (the database). Back up both, and keep the previous version's tag for the way back ([docs/DEPLOY.md](docs/DEPLOY.md)).

## More

- The first run on your server, step by step: [docs/FIRST-RUN.md](docs/FIRST-RUN.md)
- Working on Calendar: [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md)
- How it is built: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- What changed in each version: [CHANGELOG.md](CHANGELOG.md)
- The rules of the app family: [base/RULES.md](base/RULES.md)

## Licence

MIT, see [LICENSE](LICENSE).
