# Working on Calendar

One container plus PostgreSQL, built on the shared base (a copy in `base/`, its version in `base/VERSION`).

- Rules: [CLAUDE.md](../CLAUDE.md) and [base/RULES.md](../base/RULES.md). What is built now: [SCOPE.md](SCOPE.md); where it stands: [STATE.md](STATE.md); the design: [ARCHITECTURE.md](ARCHITECTURE.md); decisions: [DECISIONS.md](DECISIONS.md).
- The app's own code is in `src/Calendar/`; `base/` is a copy of the base and is not edited here.
- The parts of the interface with their code: `http://localhost:8080/base/catalog.html`.
- Development never talks to the real Google: `docker compose -f docker-compose.yml -f docker-compose.standin.yml up -d --build` starts the app with stand-ins for Google and for the hub's AI.
- Connect Google locally: start it as above, open `http://localhost:8080/standin/google/` for the client id and secret, enter them in the admin's Google settings, press Connect; the consent signs in at once as the made-up account Anna (host port 8080 must be free).
- Run without Docker: a PostgreSQL, then `BASE_DB="Host=...;Database=...;Username=...;Password=..." dotnet run --project src/Calendar`.
- The README is the product page (base rules DOC-01 to DOC-05): what Calendar does for the person who uses it, screenshots with made-up data, how to install it. Work notes, plans and decisions stay in `docs/`. Every release reads the README again, makes the screenshots again when something visible changed, and becomes a GitHub Release with notes for the people who use it.
