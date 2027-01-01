# Changelog

Versions follow SemVer. The version stands in `Directory.Build.props`.

## Unreleased

- Long windows scroll on a phone, a loading bar in the JulOS window, right click wherever there is a menu, no letter behind app pictures
- A page for people on GitHub, with pictures; installs from one file
- The icon of the app is the family's picture everywhere, and the bar over its window has the page's colour (base 2.0.1-dev.192)
- Whoever loses access loses it here at once: devices, keys, links and what runs in the background
- A person whose access ends keeps no key for another app, and nothing is read or sent for them

- Several accounts on one computer: switch between them from the desk; every app shows only the person at the desk
- A page no longer fails now and then right after somebody clicked on; the newest shared parts
- A turned phone keeps the phone view, ways out of an app stay inside the desk, an open page notices a new version
- Language, light or dark, colour, density and time zone come from JulOS; each may still be set here
- In JulOS on a phone a reload brings back this page, pulling down reloads only this app; a search in a list starts with Enter or the magnifier
- New framework: calmer pages that no longer move while they load, and the next page can be used at once
- Every page has one list of actions at every width, no press changes a page by script, dialogs are windows over the page, phone messages arrive at once
- Pages no longer move while they load on a slow connection, and no page goes through a service worker any more; notifications stay.
- The app keeps its bar of places inside JulOS on a phone; wide windows on a computer.
- The newest shared base (2.0.1-dev.135): when JulOS refuses a permission, the page says why instead of showing the same page again.
- Back closes the window over the page first: the button of the browser, a swipe or the phone's key; an entry you have begun asks, as with the cross. In a window of JulOS the arrow stands in the title bar (base 2.0.1-dev.125).
- Back means back: the cross, Cancel, Save and Delete lead to where you came from, with its filter and scroll place; on a computer an arrow before the heading does the same (base).
- When JulOS takes its Google away while an account is connected, the page says so and what to do.
- Hiding a notice says so.
- When JulOS allows Google later, the app notices by itself (base 2.0.1-dev.114).
- Pausing, deleting and changing a routine can be taken back; a deleted one is kept for 30 days.
- A routine that does not fit says why and suggests a free place you can take (and take back).
- The app tells a block it skipped itself from one you left out.
- Routines can have a colour and a symbol; without one the app gives a fixed one.
- Routines are a week: a row for each, a sign for each day that you tick; what does not fit says why and offers a free place. Saving in a window no longer loads the page.
- Month: a bar that goes on ends flush with the edge of its field, also in the first and the last week shown (there it looked finished).
- Overview: an entry over several days is one wide band with its name written vertically, named once and running through its days, instead of standing on every day; days with nothing but such bands are one low line. Also when the list loads more.
- **Connecting Google in one go:** also inside JulOS' window and in the phone app (Google opens in a window of its own that closes again), the last step happens by itself, your own calendars are there at once and one page asks which others to show.
- When the app may not use JulOS' Google yet, the page says so and has one key "Allow in JulOS"; after that it works at once, no waiting.
- Fix: whole-day entries stood one day too early in the week, three days and the day when an ad blocker was on (base 2.0.1-dev.105).
- The app is called "Kalender" in German.
- On a phone a week shows an all-day entry of one day on one line.
- The icon keys in the foot of a window are round and easy to hit; on a phone no keyboard jumps up when a window opens.
- Base 2.0.1-dev.97: every part of the base this app uses is now in a tag (no trial copy any more).
- Week and day open at your day (settings), no longer at midnight because of a night shift; what lies before it is said in a pale line above the hours ("Night drive until 06:00").
- The overview's bar stands at the same height as in the other views.
- Overview on a wide screen: a narrow list, beside it the chosen appointment (or the next one) with "Edit" and "Delete"; the line between them can be dragged.
- A change that was lost or replaced at Google also appears under the bell, once, and opens "Changes".
- Calendar list: right click or long press offers "Show only this one" (with Undo), "Change colour" and "Settings".
- Year and small month: up to three dots per day in the colours of its appointments.
- A block that lies on another appointment shows a small sign ("Liegt auf …"), and its window says the same.
- Day, days and week: an entry over several days is one bar in the all-day row; a full row says "+n" and leads to the day.
- An entry with a colour of its own shows its calendar's colour as a stripe.
- Month: an appointment has its time (also one past midnight, on its first day); all-day ones and those from 24 hours on are bars across the days.
- Nothing appears or disappears above the calendar any more: what did not arrive at Google, and a lost connection, stand on top of "Changes" (and at the account in the calendar list).
- A repeating task of To-Do is not laid before its due day (done today, the next one waits); an overdue one at once, single tasks as before.
- A copy opens with the original's date, the new-entry window asks before typed text is dropped, the question for a dragged series is asked once, "Keep editing" is shorter.
- On a phone the search is a line of the page's menu, no longer in the view sheet.
- A new entry for today starts at the next full hour (late in the evening at 23:00), other days at 09:00.
- Changes: on a phone the state stands under the words; an account is named only for a calendar of another account than the default one.
- Routines no longer say in a blue box that a new plan is made in a minute.
- Fixed dates on a phone: one line for each link, a red bin, a title that fits, no dot before the count.
- Removing a link, a birthday, a routine or a calendar asks in a window over the page; "Delete calendar" is a red key of its own.
- Taking a change back on the Changes page asks about the guests as saving does (the buttons are no longer squeezed).
- The overview reads on as one list: a month that goes on in a loaded piece is not named again.
- Changes says what really changed ("End from 15:00 to 16:00"), takes a repeat rule written another way as the same, and counts of one read in the singular.
- The search shows what is nearest first, also behind many later entries, and loads on by itself instead of stopping at 20.
- The Changes page loads on by itself; no "Next" key, and a day that goes on is not named again.
- "Google and calendars" leads to giving out and reading in calendars as .ics files again (the card "As a file").
- Tasks come from To-Do: the planner lays its open tasks as blocks, a tick on a block or on the chip of the day counts in To-Do and can be taken back, and To-Do is told the planned time.
- Removed: Calendar's own tasks and areas, the read-in of Google Tasks, and the task paths of the door for other apps (dates stay). Nothing is deleted from the database.
- Files can be attached to an entry, from this device or from the Files app (up to 10 per entry), opened, saved to Files and removed (with Undo). The window of an entry asks before it is left with unsaved changes. They stay in this app: nothing of them goes to Google, the AI, .ics files or the family.
- Moving a series to another calendar and back while Google's answer was lost no longer brings back a date you had deleted.
- The AI adds and changes without asking, but only in calendars you freed one by one with "The AI may change entries here" (also "Plan" and your further calendars; off after the update). Deleting always asks, guests are never touched.
- Keyboard shortcuts on the calendar (T today, D X W M Y A the views, C new, S search, arrows back and on; "?" lists them and turns them off) and "Print" in the page's menu.
- Up to five Google accounts per person: each brings its own calendars and can be disconnected by itself. A calendar two accounts see is shown once. For the AI nothing is freed by itself, also "Plan" on a new connection.
- Day, from and to stand in one line with the date as "Tue, 22 Dec"; when you change the start, the end moves along, also past midnight.
- When only one answer is possible at saving a series, it is said in one sentence.
- The window of an entry is new: title, day and times on top, then one line each for calendar, reminders, repeat, place, note, colour and kind that opens with a tap; two columns on a computer. A tap on an empty time opens a small window with only the title and the times.
- Which dates of a series and whether guests get a mail is asked when you save or delete, not before.
- A filled place has a "Route" button that opens your map app.
- New-entry dialog: "More options" opens the full form (before, the dialog just closed).
- The plan follows routine edits: a shortened routine or a fixed routine with a new start is laid again, and a new title of a routine or task renames its planned blocks (Changes shows it and can take it back).
- The morning plan also runs for people who only have tasks.
- An overdue task is planned as soon as possible from today; if it does not fit, the plan says "overdue".
- A fixed routine that is set more than once a day is refused with a note on the field.
- Deleting an app key with its data is one change in the list, not one per task.
- Google writes are safe to repeat and to run side by side: an entry is sent with its own event id (a lost answer no longer makes a second event), one round per person at a time, and an edit changes only what the app owns, so guests and other data you added in Google stay.
- A gone own calendar is retried with a growing wait instead of every 30 seconds, and the first read of a large calendar starts at the window's start, so it no longer fails on its history.
- Quick entry reads "heute Morgen 7", "morgen früh 8", "um 10.05" (a time, not 10 May) and "10-2pm" (10:00-14:00) correctly.
- The AI's day context now includes repeating entries, counts only busy time as busy, finds every free gap of the day, and says when a list was cut.
- Fixed dates from a link: repeat rules are read in full (weekdays, month and day limits) or the event is left out; dates taken out or changed in another time form match; a link is read once when added; reading To-Do has a time limit.
- The full entry sheet has an end date: entries over several days and entries past midnight keep their end when saved (before, saving cut them to one day).
- The Changes page lists the runs of the planner again (who started each, what it made, moved and removed; a taken-back run says so), each opening the run; the undo of the newest run stays the first row.
- The key of another app stops working when its person is blocked or no longer active; a key is switched off by deleting it (the unused "enabled" flag is gone). The counter of a key's use names its owner in the statement.
- Dead code removed: unused store methods and the unused read-in of Google Tasks.
- New-entry dialog: "More options" opens the full form in the same dialog (before, the dialog just closed).
- Events read from Google show every Google colour (lavender, sage and flamingo as the nearest of ours) and the calendar's default reminder; saving an entry without changing them leaves them as they were in Google.
- Putting back an entry the AI deleted brings back its place, note, colour, repeat, dates taken out and reminder (the 30-day bin's Undo already did).
- Base 2.0.1-dev.3. Dates read the same everywhere ("30 Nov 2026, 13:05" in stamps, a short date in lists); toasts say what happened ("Eintrag hinzugefügt.").
- The round "+" on the phone opens the new-entry dialog as a dialog; on a wide screen there is one "+ New" only.
- Settings, "Time and day": Save and Cancel appear in the bar once you change a field (on a phone in the pill).
- The full entry sheet has an end date: entries over several days and entries past midnight keep their end when saved (before, saving cut them to one day).
- New-entry dialog: "More options" is back next to Cancel and Add, in one row also at 375 px (an icon on a phone).
- The "More" tab of the pill looks current while you are on Plan or Changes.
- Room under the content, so the pill and the round "+" no longer cover the last row.

## 1.0.0 (2026-12-13)

- Base 2.0.0-dev.71. "+ New" is base's page action in the head on a wide screen (the round "+" above the pill on a phone); it opens a small dialog with title, day, from/to and all day, and "More options" leads to the full form.
- Deleting an entry is at once: a toast with Undo, and the entry stays 30 days in the bin (also at Google it is removed, and Undo writes it back). Only an entry that repeats asks "this one or all" in a small dialog. Done and Skip of a block are at once with Undo.
- "Time and day" is back on the Settings page (Save is inside its card); the Plan page keeps the routines and "Plan now". Questions before deleting a routine, a link or a birthday name the item in the title.
- A To-Do chip keeps its title and the "opens To-Do" icon on one line; a long title is cut with an ellipsis.
- On a wide screen "+ New" stands in the page head of every view; on a phone the round "+" above the pill stays.
- On the wide schedule the "Show family" switch stands in the same centred column as the title and the list.
- The pill says "Overview" (Übersicht) for the schedule; the page title stays "Schedule".
- While Google is not connected, waiting entries are not tried and not counted; once connected they go at once. "Sync now" also tries your waiting entries at once.
- The Calendar uses the base's phone shell (base 2.0.0-dev.70): the pill with Schedule, Day, Week, Month and "More" (Plan, Changes), the round "+" above it, the calm top bar with the title and the menu; on a wide screen the side menu and "+ New". The own hamburger menu and round button are gone.
- When the own calendar is gone at Google, the Google card has the button "Make the own calendar again": the waiting entries are then written into the new calendar.
- The morning plan runs again (the date of the last morning run was read wrongly and stopped it for good).
- Every entry link and "+" of a view brings you back to that view; a delete opened from the day lands on the day.
- "Show family" is the same switch on Day, Week, Month and Schedule and stays on when you move between them.
- One way to make an entry: the words field appears only when the AI is connected; otherwise "/words" opens the form with your text as the title.
- "Plan now" stands once, on the Plan page; the day's fold shows the plan and a link "Open the plan". A To-Do chip has an "external" icon and says it opens To-Do.
- Schedule on a wide screen: the title stands over the centred list.
- When writing to Google keeps failing, the Google card says how many entries and when the own calendar is missing; the entry says "Could not be written to Google".
- The entry sheet is tidier: the custom-repeat fields, "repeat until" and "pause after" show only when they fit; one hint for the quick line; the head and the buttons have room, and Delete, Cancel and Save stand in one row.
- "Keine Uhrzeit? Als Aufgabe an To-Do" sends the day only, never a time.
- After a delete, add or save you land in the view you came from (schedule, day, week or month). A delete shows "Undo" in its toast.
- "Done" and "Skip" on a block of a routine say so in the toast; "Delete all" of a series is marked as dangerous; an end before the start says "The end must be after the start."
- Settings: on a phone and a tablet the settings page lists the areas and sign-out; "Google is not set up yet" leads an administrator to the outside accounts; "Time and day" stands once, on the Plan page, with a row that leads there.
- The Plan page's notice "something changed, a new plan follows" shows only while a change is newer than the last plan.
- Day: the arrow of "Overview and hints" turns, the words field's button sits inside the card, the plan line wraps, the overview is a list.
- Schedule: a centred list of a readable width on a wide screen. Month: the grid fills the screen; a phone shows more of each title. Week and day: a short entry keeps its title and drops the time first; "Show family" says so when nothing comes.
- Entry colours are stronger in dark mode and "tomato" is a clear red. On Changes the undo of the last run is a row of the list.
- Developers can connect Google locally through the stand-ins (the consent now ends connected as a made-up account).

## 1.0.0-dev.4 (dev tag, 2026-12-12)

- The new-entry sheet has "No time? As a task to To-Do": the line goes to To-Do as a task due on the sheet's day instead of becoming an entry. Shown when Calendar is connected to To-Do and the person signs in through the centre.

## 1.0.0-dev.3 (dev tag, 2026-12-12)

- To-Do's open tasks with a due day show as a small line on their day (schedule, day, week, month); a tap opens the task in To-Do. It needs Calendar connected to To-Do ("Connect to another app", right "plan") and the person signing in through the centre.

## 1.0.0-dev.2 (dev tag, 2026-12-12)

- New views after the owner's choice: a schedule of the coming days is the start page, a month with titled chips, a day with a line for now, a week of three days on a phone and seven on a wide screen. A menu at the left and one "+" at the bottom right replace the bar at the bottom.
- Entries get repeat (every day, week, month, year or a custom interval, until a date), place, note, colour and a reminder (bell and phone push). A repeat is changed or deleted for one date or for all of them. Google carries all of it.
- Quick entry without AI: "Dentist Fri 3 pm" in the title line fills the date and the times.
- The family sees each date of a shared repeat, not only its first one.

## 1.0.0-dev.1 (dev tag, 2026-12-11)

- Moved to the shared base 2.0 (dev.68): server pages, sign-in through the hub, the look of the app family; the AI's changes are recorded and can be undone where the base allows it.
- Added: the image is published as `ghcr.io/juloc/calendar` on every version tag (dev tags too), and `store/install.json` lets the docker app's store install the app.
- Fixed: a routine that runs "N times a week" is no longer planned into a week before its start date (or after its end date) and no longer shows up as "did not fit" there; in the week of its start date only the days from it count.
- Moved to the shared base 0.5.0: the AI now goes through the base's one client, with the same messages as before. The hub's address and key are entered in the new "Connections" card of the settings (an administrator); the key you stored before moves over by itself. Each person switches the AI on and sets the daily limit in the base's AI card.
- A person's AI calls are counted by their own day (their time zone from the plan settings), not by the day in UTC. The count of the day of the update starts again from zero.
- The settings page shows its cards in two columns on a wide screen; the choices in the calendar list (AI visibility, sharing) are the new drop-down lists.
- The app is installable and works offline the way every app of the family does (the base makes the icon, the manifest and the offline shell); the icon is now the clock in the app's colour.
- The Compose file and the image follow the base's rules: two volumes, a fixed database password inside the stack, the health check in the image.

## 0.2.0

- Day and Week show an overview of the day and hints (overlaps, short buffers, what did not fit), without any AI.
- With the hub's AI set up: one sentence on Day or Week becomes a proposal (an entry, a move, a task, a routine, or a question back), shown in a sheet; only the person's confirm makes it, through the normal endpoints.
- The AI gets only what the person allows per calendar, never notes, calendar names or the other person's own things; a limit per person and day (20) and for both (60).
- The hub address may be typed as the root or as the AI address the hub shows; a bridge that is not signed in shows as "not available".
- The plain overview of a day is made fresh on every view, so a change after the morning run shows at once.

## 0.1.0

- Made from base 0.3.4 with `new-app.sh`.
