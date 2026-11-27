# Changelog

Versions follow SemVer. The version stands in `Directory.Build.props`.

## 0.2.0

- Day and Week show an overview of the day and hints (overlaps, short buffers, what did not fit), without any AI.
- With the hub's AI set up: one sentence on Day or Week becomes a proposal (an entry, a move, a task, a routine, or a question back), shown in a sheet; only the person's confirm makes it, through the normal endpoints.
- The AI gets only what the person allows per calendar, never notes, calendar names or the other person's own things; a limit per person and day (20) and for both (60).
- The hub address may be typed as the root or as the AI address the hub shows; a bridge that is not signed in shows as "not available".
- The plain overview of a day is made fresh on every view, so a change after the morning run shows at once.

## 0.1.0

- Made from base 0.3.4 with `new-app.sh`.
