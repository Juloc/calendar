# Lessons (calendar)

What went wrong once here, why, and what prevents it now (C-19). Nothing private.

- **A page's Post does not run its Load.** The entry sheet set its texts in `Load` only, so Add and "Read the line" crashed with a missing text (2026-12-12). A page that needs its texts in `Post` sets them there; `EntrySheetPageTests` posts the sheet as a browser does.
- **An app rule loses to the kit's rule with the higher specificity.** The menu drawer (`.app-drawer`) was placed by the kit's `.menu[popover]` at the right, under the head. Look at the stopgap in the browser, and give an app rule on a kit element the kit's selector plus its own class.
- **The walkthrough's pictures stop at the sign-in pages** when the seed has no signed-in pages listed. Look at the signed-in pages by hand (375 and 1440, light and dark) before a merge; a builder's green check is not a look.
