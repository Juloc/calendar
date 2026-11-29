# Screenshots

The pictures in the main README. They show the real program on a throwaway stack with the stand-in for Google (`docker-compose.standin.yml`): no real Google account and no call to Google's servers. Everything on them is made up: the account `anna`, the stand-in's account `anna@example.com` with its calendars, the dates ("Team meeting", "Call with Sam", "Dentist", …), the routines, the areas and the tasks, and the birthday of "Grandma Rose". The password of the account is random and thrown away with the stack (SEC-06, CLAUDE.md rule 5).

| File | Shows |
|---|---|
| `day-wide-light.png` | Day (1440 wide, light): the overview of the day, the hint about what did not fit, and the timeline with dates, routine blocks (walk, training, reading) and a task block. The hero of the README |
| `week-wide-light.png` | Week: seven days with dates, blocks and a birthday, and the hints of the week |
| `plan-wide-dark.png` | Plan, tab Routines (dark): what did not fit and the routines with how often and when they fit |
| `tasks-wide-light.png` | Plan, tab Tasks: the inbox with areas and due dates |
| `settings-wide-light.png` | Settings: the Google connection (the stand-in) and the calendars that are read |
| `day-phone-dark.png` | Day on a phone (390x844, dark): the overview, the hint and the start of the timeline |
| `block-phone-light.png` | Day on a phone (light): a walk tapped, with done and skip |

The pictured days are always the week after the run (the next Monday and the six days after it), so the whole week lies ahead of the planner whenever the pictures are made; the dates in the pictures change with each run.

## How they are made

```bash
dev/screenshots.sh
```

The script starts a throwaway stack under its own Compose project (`calendar-shots`, `docker-compose.yml` plus `docker-compose.standin.yml` plus `dev/screenshots/compose.yml`, which publishes no port, so it runs next to any other stack), reads the setup code from the app's log and runs Playwright in a container in the app's network (`dev/screenshots/`, image `mcr.microsoft.com/playwright`). The spec `dev/screenshots/screenshots.spec.mjs` makes the first account through the setup endpoints (the authenticator code is computed from the secret), sets English, enters the stand-in's client from `/standin/google/`, connects through the stand-in's consent page, adds the made-up dates, routines, areas and tasks, plans, waits until everything reached the stand-in's calendar, and takes one picture per test. A picture is refused when a toast stands, an entry still waits for Google, an API call failed or the page is wider than the screen. ImageMagick then reduces each picture to 256 colours (well below 200 KB) into this folder, and the stack is removed with its volume.

Needs Docker with Compose 2.24 or newer and ImageMagick (`magick`). `SHOTS_KEEP=1 dev/screenshots.sh` keeps the stack for a look (`docker compose -p calendar-shots ...`); `dev/screenshots.sh down` removes it. Traces of a failed run are in `~/.cache/calendar-shots/out/results`.

Not shown: the sentence that becomes an entry (needs the hub's AI), the family's busy times (needs a second person), the changes page, the fixed dates from a feed, a phone in landscape.
