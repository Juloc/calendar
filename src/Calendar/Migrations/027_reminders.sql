-- Several reminders per entry (docs/ARCHITECTURE.md, reminders): up to five (Google's limit), each the minutes before the start. The single values move over.
alter table entry add column reminders smallint[] not null default '{}' check (cardinality(reminders) <= 5 and 0 <= all (reminders) and 10080 >= all (reminders));
update entry set reminders = array[remind_minutes] where remind_minutes is not null;

alter table google_calendar add column default_reminders smallint[] not null default '{}' check (cardinality(default_reminders) <= 5);
update google_calendar set default_reminders = array[default_remind_minutes] where default_remind_minutes is not null;
alter table google_calendar drop column default_remind_minutes;

-- each reminder of an occurrence is sent once: what was sent before keeps its minutes, so nothing comes twice
alter table entry_reminder add column minutes_before smallint not null default 0;
update entry_reminder r set minutes_before = e.remind_minutes from entry e where e.id = r.entry_id and e.remind_minutes is not null;
alter table entry_reminder drop constraint entry_reminder_pkey;
alter table entry_reminder add primary key (entry_id, occurrence_start, minutes_before);
alter table entry drop column remind_minutes;

-- the journal's snapshots say it the new way too, so a change made before can still be taken back
update entry_change set before_json = (before_json - 'remindMinutes') || jsonb_build_object('reminders', case when before_json->>'remindMinutes' is null then '[]'::jsonb else jsonb_build_array(before_json->'remindMinutes') end) where jsonb_exists(before_json, 'remindMinutes');
update entry_change set after_json = (after_json - 'remindMinutes') || jsonb_build_object('reminders', case when after_json->>'remindMinutes' is null then '[]'::jsonb else jsonb_build_array(after_json->'remindMinutes') end) where jsonb_exists(after_json, 'remindMinutes');

-- the calendars the app writes into are read again, so their events' further reminders come in
update google_calendar set sync_state = 'needs_full', sync_token = null where is_own;
