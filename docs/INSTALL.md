# Running Calendar

For your Google calendar you need a public address with HTTPS for the app (Google requires it) and a Google project of your own, which takes about 15 minutes once: [FIRST-RUN.md](FIRST-RUN.md) walks you through it.

Open the app, enter the setup code from the log and create the first account (password, authenticator app, recovery codes). Then enter the Google client in the settings and connect your calendar. There is nothing to configure in files: the settings live in the app. Behind your reverse proxy, set its address in the app (Settings, Installation, trusted proxies).

**Backup:** everything worth keeping is in the two volumes `data` (the server's key file) and `db` (the database). Back up both, and keep the previous version's tag for the way back ([DEPLOY.md](DEPLOY.md)).
