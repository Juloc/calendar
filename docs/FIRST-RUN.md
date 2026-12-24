# First run on your server

What the owner does once, as short as it can be. **Nothing here is typed into a compose file or an `.env` file:** the two Google values and the AI key are entered in the app itself and stored encrypted in its database (OPS-02, OPS-03). Status: written from the architecture and the stand-in tests; **no step with the real Google or the real server has been run yet**, so wording of Google's console is from Google's help pages ([ARCHITECTURE.md](ARCHITECTURE.md) 2.4) and may differ a little.

You need: a public name for the app with HTTPS (for example `https://calendar.example.org`, a real domain, **not** an IP address and not a private suffix such as `.home`), a reverse proxy that already does HTTPS for your other apps, and your own Google account.

## 1. Google, once (about 15 minutes, in your own browser)

1. Open the Google Cloud console and create a project (any name, for example "Family plan").
2. **APIs & Services, Library:** enable **Google Calendar API**. (Only if you want the one-time read-in of Google Tasks: also **Google Tasks API**.)
3. **Google Auth Platform:**
   - *Branding:* app name, your support and developer mail.
   - *Audience:* user type **External**, then **Publish app** so the status is **In production** (not *Testing*: in Testing, Google ends the connection after 7 days).
   - *Data Access:* add exactly these scopes, nothing else:
     - `https://www.googleapis.com/auth/calendar.calendarlist.readonly`
     - `https://www.googleapis.com/auth/calendar.events.readonly`
     - `https://www.googleapis.com/auth/calendar.app.created`
     - `https://www.googleapis.com/auth/calendar.events.owned` (to edit your own calendars in the app; added 22 Dec: add it in the console, then **each person connects again**. Reading goes on without that.)
     - optional, only for the Google Tasks read-in: `https://www.googleapis.com/auth/tasks.readonly`
4. **Clients, Create client:** type **Web application**. Authorized redirect URI, exactly:

   ```
   https://<your public address>/google/callback
   ```

   Create it and copy **Client ID** and **Client secret** (the secret is shown in full only now).

Google will show the app as "unverified" to anyone who connects (it is yours and one other person's). That is expected: **Advanced**, then **Continue**. If the console offers only a mode tied to your own account, stop and tell the orchestrator: the second person could not connect then (the one known risk, ARCHITECTURE 2.4).

## 2. The server, through Dockhand

The app is one Compose stack (the app, PostgreSQL, a one-time `init` step; one volume `data`, no variables, no secret in the file).

1. Put `deploy/stack/docker-compose.yml` into your private stack repository as the stack `calendar`. Dockhand takes it from Git: *sync from Git*, then *deploy* (details in [DEPLOY.md](DEPLOY.md)).
2. **The image:** the stack pins `ghcr.io/juloc/calendar:X.Y.Z`, made by the release workflow from a tag (your yes for every tag).
3. **The proxy:** forward `https://<your public address>` to port `8107` of the Docker host. The proxy must send the `Host` header unchanged and `X-Forwarded-Proto: https` (the redirect address is built from them, and it must be the same as the one in step 1.4). Then, in the app, *Settings, Installation*, set the trusted proxies to your proxy's address.
4. **First account:** read the one-time setup code in the log of the app container (Dockhand, container `app`, logs: "FIRST SETUP … enter this setup code"), open the address, make your account.

## 3. In the app, once (as the administrator)

- *Settings, Installation, Google:* paste **Client ID** and **Client secret**. The page shows only the last four characters afterwards.
- *Settings, Google:* **Connect**, choose your account, Advanced, Continue, keep all permissions ticked. Tick the calendars to read. The app makes a calendar of its own in your Google account. Your own Google calendars can also be edited in the app (switch per calendar, on by default); calendars of others are only read. Per calendar you can also let the AI change entries there (off by default). **More accounts** (up to five): *Connect another account* on the same page; each account needs its own consent, and while the console project is unverified the same warning.
- *Optional, the AI:* *Settings, Connections (administrator):* the hub address (its root, or the AI address the hub shows, `https://<hub>/api/ai/v1`; both work) and the key the hub made for this app (JulOS, Settings, AI, Apps). Without it the app plans as usual; the AI parts stay hidden.
- *Settings, People:* add the second person (an invitation or a one-time code, as the base does it).

## 4. What the second person does

1. Opens the address on her or his phone, signs in with the account made in 3, and installs the app to the home screen if wanted.
2. *Settings, Google, Connect*, chooses their own Google account, Advanced, Continue, keeps all permissions ticked (four), ticks the calendars to read.
3. If you want to see each other's free and busy time: in Google Calendar, share the calendar with the **other** person's Google account (read access), then, in the app, tick it and choose what the AI may see of it. Nothing is shared unless done here, and each person's own entries and tasks stay their own.

## 5. After that

- **Backup:** everything is in the one volume `data` (database, key file, database password). Back that volume up; without the key file the stored Google tokens cannot be read.
- **Disconnecting:** *Settings, Google, Disconnect* disconnects ONE account and revokes its token; the calendars the app made in it can be kept or deleted from there. Other accounts stay.
- **Updates:** raise the image pin in the stack repository, sync, deploy (the same as JulOS).

## What is not checked yet

The real Google console and consent screen, publishing "in production, not verified" for two accounts, the own calendar showing on both phones, a refresh token that lasts more than 7 days, and everything with the real hub. These are the owner's checks, listed in [ARCHITECTURE.md](ARCHITECTURE.md) section 9.
