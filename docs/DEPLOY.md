# Deploying (nothing here is done by this repository)

The owner's stack repository takes `deploy/stack/docker-compose.yml`; the image comes from the release workflow. Nothing is pushed from a developer's machine. The steps in Google and in the app are in [FIRST-RUN.md](FIRST-RUN.md).

## The parts

- `.github/workflows/release.yml`: on a tag `vX.Y.Z` that equals `<Version>` in `Directory.Build.props` it builds and pushes `ghcr.io/juloc/calendar:X.Y.Z` (actions pinned by commit, fewest permissions; the digest goes to the run's summary). `build.yml` builds every push to `main`.
- `deploy/stack/docker-compose.yml`: stack name `calendar`, three services (`init` runs once, `db` PostgreSQL 18, `app`), one volume `data` that holds the database, the server's key file and the database password. **No variable, no `.env`, no secret in the file:** the Google client and the hub's AI key are typed into the app's settings and stored encrypted (OPS-02, OPS-03). The stand-in for Google is never switched on there (a test reads the file).
- One published port: **8107** on the Docker host.

## What the owner does

1. **Release.** Tag `vX.Y.Z` (the version in `Directory.Build.props`); the workflow makes the image. The owner's yes for every tag.
2. **Stack.** Copy `deploy/stack/docker-compose.yml` into the stack repository as the stack `calendar` (the tag in it is the release), create the stack in the Compose manager, sync from Git, deploy. The owner's yes for every push and deploy.
3. **Proxy.** One route for the app's public host name to the Docker host, port 8107 (plain `reverse_proxy`, the `Host` header unchanged, `X-Forwarded-Proto: https`). Then, in the app, *Settings, Installation*: the trusted proxies.
4. **First account.** `docker compose logs app` shows a setup code once; opening the address and entering it makes the administrator.
5. **Backups.** The volume `data`. Without the key file in it the stored Google tokens cannot be read (both people would connect again).
6. **Update.** Raise the tag in the stack file, sync, deploy. Migrations run at the start.
