-- Every calendar has its own colour in all views (docs/ARCHITECTURE.md 3.9). google_color_hex: the backgroundColor the calendar list reports ("#rrggbb"); color_choice: the person's own pick of the ten category colours, null is "as in Google".
alter table google_calendar
  add column google_color_hex text check (google_color_hex ~ '^#[0-9a-f]{6}$'),
  add column color_choice smallint check (color_choice between 0 and 9);
