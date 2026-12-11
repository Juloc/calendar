# Deploying (nothing here is done by this repository)

The owner's stack repository takes `deploy/stack/docker-compose.yml`; the image comes from the release workflow. Nothing is pushed from a developer's machine. The steps in Google and in the app are in [FIRST-RUN.md](FIRST-RUN.md).

## The parts

- `.github/workflows/release.yml`: on a tag `vX.Y.Z` or `vX.Y.Z-dev.N` that equals `<Version>` in `Directory.Build.props` it builds and pushes the public image `ghcr.io/juloc/calendar:<version>` (actions pinned by commit, fewest permissions). `build.yml` builds every push. `store/install.json` lets the docker app's store install the app.
- `deploy/stack/docker-compose.yml`: stack name `calendar`, two services (`app`, `db` PostgreSQL 18.7), two volumes `app` (the server's key file) and `db` (the database); the database has no port. Since 1.0.0-dev.1 (2026-12-11) the live stack runs this file; the 0.2.0 volume `data` stays untouched beside it as the way back (the old file is `docker-compose.yml.bak-0.2.0` in the stack folder). The stand-in for Google is never switched on there (a test reads the file).
- One published port: **8107** on the Docker host.

## What the owner does

1. **Release.** Tag `vX.Y.Z` (the version in `Directory.Build.props`); the workflow makes the image. The owner's yes for every tag.
2. **Stack.** Copy `deploy/stack/docker-compose.yml` into the stack repository as the stack `calendar` (the tag in it is the release), create the stack in the Compose manager, sync from Git, deploy. The owner's yes for every push and deploy.
3. **Proxy.** One route for the app's public host name to the Docker host, port 8107 (plain `reverse_proxy`, the `Host` header unchanged, `X-Forwarded-Proto: https`). Then, in the app, *Settings, Installation*: the trusted proxies.
4. **First account.** `docker compose logs app` shows a setup code once; opening the address and entering it makes the administrator.
5. **Backups.** The volumes `app` and `db`. Without the key file in `app` the stored Google tokens cannot be read (both people would connect again).
6. **Update.** Raise the tag in the stack file, sync, deploy. Migrations run at the start.
