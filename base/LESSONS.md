# Lessons

What went wrong in the base or an app of the family, so it happens once (DOC-06). Read this before you start work. After a mishap,
write three lines in the app's `docs/LESSONS.md`: what happened, why, what prevents it now (a rule, a test, a check). A lesson that
matters for other apps also goes here, through the base chief chat. Nothing private: no names, hosts, paths or real data (SEC-06).
A lesson that keeps coming back becomes a rule.

## Releases and versions

- **An app got unreleased code from a sync** (0.4.5). `sync-base.sh` copied the working tree of the base, not a release. Now it takes the newest release tag; `--head` only on purpose. *Prevents it:* decision 90.
- **Two chats released the same repository and did not know of each other** (0.4.10). The chief learned of a release only from `git log`. *Prevents it:* a chat that releases a shared repository tells its chief chat; versions and state are looked up live, never remembered.
- **Versions came from memory and were months old** (0.4.11). Packages and actions were behind, and nobody noticed. *Prevents it:* OPS-07, `scripts/outdated.sh` before every release, Dependabot every week.
- **An approval was passed on by another chat.** A yes that another chat reports is not the owner's yes. *Prevents it:* ask the owner in your own chat before a push or a release.

## Server

- **An app's own icon was never served** (0.4.0 to 0.4.5). The base mapped endpoints for `/icon.svg` and the PNGs, and routing picks an endpoint before the static files, so the app's file in `wwwroot` never won. *Prevents it:* the base maps no endpoint for a file the app has; a test with an app file.
- **One sign-in kept about 70 MB for minutes** (until 0.4.7). The 64 MiB of a password hash were collected, but the GC kept its regions. *Prevents it:* `Memory.GiveBack()` (an aggressive collection plus `malloc_trim`) after the hash; measure memory after a sign-in.
- **The health check cost more CPU than the idle app** (until 0.4.7). `dotnet App.dll health` every 30 s started a whole runtime (about 0.7 % of a core). *Prevents it:* the health check asks with bash over `/dev/tcp`; measure idle CPU with and without the check.
- **A cookie with `SameSite=Strict` does not work in a frame of another site.** *Prevents it:* the hub shows an app in its window only when both are the same site.

## The look

- **A control ran out of the phone screen** (0.4.5). Four buttons in a dialog foot were wider than 375 px, and the arrow of a split button was cut off. *Prevents it:* look at every new control at 375 px before calling it done.
- **A hidden column moved the first column to the edge** (until 0.4.5). The padding rule asked for `:first-child`, which a hidden check-box column still is. *Prevents it:* look at a table with its optional parts on and off.
- **A catalogue demo showed `[object Object]` for months** (0.4.0 to 0.4.7). *Prevents it:* after a change to a part, open its catalogue entry.

## Tests and tools

- **A test read the Dependabot settings as a workflow** (0.4.11). It took every `*.yml` under `.github`. *Prevents it:* a test selects exactly the files it means.
- **The privacy test failed in every git worktree** (until 0.4.7). In a worktree, `.git` is a file that holds a local path. *Prevents it:* the test skips that file; tests run in worktrees too.
- **A build chat could not start because the disk was full.** The Docker build cache had grown to 18 GB. *Prevents it:* remove probe images and containers after use, and empty the build cache now and then.
- **A memory dump nearly went into a public commit** (0.4.12). A crashed git left a 2.6 MB core file in the repository, and `git add -A` took it. *Prevents it:* `.gitignore` has `core.[0-9]*`; look at `git status` before every commit, not only at `git diff`.
