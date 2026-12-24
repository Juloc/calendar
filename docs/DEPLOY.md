# Deploying (nothing here is done by this repository)

The owner's stack repository takes `deploy/stack/docker-compose.yml`; the image comes from the release workflow. Nothing is pushed from a developer's machine. The steps in Google and in the app are in [FIRST-RUN.md](FIRST-RUN.md).

## The parts

- `.github/workflows/release.yml`: on a tag `vX.Y.Z` or `vX.Y.Z-dev.N` that equals `<Version>` in `Directory.Build.props` it builds and pushes the public image `ghcr.io/juloc/calendar:<version>` (actions pinned by commit, fewest permissions). `build.yml` builds every push. `store/install.json` lets the docker app's store install the app.
- **The store is the way (since 2026-12-11, the owner's choice in the docker app's chat):** the hand stack `calendar` and its volumes were taken down on the server; a copy of the old 0.2.0 volume is kept by the docker app (`manual-2026-12-11-calendar_data`). The docker app's catalog reads this repository's tags, so every version tag is offered there, and the store installs `store/install.json` (volumes `data` and `db`, the `proxy` network).
- `deploy/stack/docker-compose.yml`: the hand stack as it ran for 1.0.0-dev.1 (stack name `calendar`, volumes `app` and `db`, port 8107). Not live any more; kept as a reference for a server without the store. The stand-in for Google is never switched on there (a test reads the file).
- One published port: **8107** on the Docker host.

## What the owner does

1. **Release.** Tag `vX.Y.Z` (the version in `Directory.Build.props`); the workflow makes the image. The owner's yes for every tag.
2. **Stack.** Copy `deploy/stack/docker-compose.yml` into the stack repository as the stack `calendar` (the tag in it is the release), create the stack in the Compose manager, sync from Git, deploy. The owner's yes for every push and deploy.
3. **Proxy.** One route for the app's public host name to the Docker host, port 8107 (plain `reverse_proxy`, the `Host` header unchanged, `X-Forwarded-Proto: https`). Then, in the app, *Settings, Installation*: the trusted proxies. When the proxy is a container on the same network, the stack can name it instead: `BASE_PROXY_TRUSTED: caddy` (the container's name) in the app's environment; without either, the app does not believe the visitor's address the proxy hands on.
4. **First account.** `docker compose logs app` shows a setup code once; opening the address and entering it makes the administrator.
5. **Backups.** The volumes `app` and `db`. Without the key file in `app` the stored Google tokens cannot be read (both people would connect again).
6. **Update.** Raise the tag in the stack file, sync, deploy. Migrations run at the start.

## Update and the way back

Tested on a copy on 13 Dec: data made with 1.0.0-dev.4 (a weekly entry with place, colour and reminder, a single one, a deleted one) opened unchanged in the new version, and the session stayed signed in. Calendar's own migrations did not change since 1.0.0-dev.4; the base adds its new tables at the start.

**Before the update:** back up both volumes (`data` holds the key file, `db` the database), or at least `pg_dump -Fc` of the database plus a copy of `data`. Keep the previous image tag.

**The way back**, two tested ways:

1. Start the previous image tag on the same volumes. The old version starts on the database of the new one (in the test it started and answered its health check).
2. If that is not enough: stop the app, restore the dump into an empty database (`drop schema public cascade; create schema public;`, then `pg_restore --no-owner`), put back the copy of `data`, start the previous tag.
