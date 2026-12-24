-- The AI writes without asking only into a calendar the person freed (ai_edit), THE own one "Plan" included; the AI's own calendar is free by its making.
-- The update frees nothing: "Plan" never had the switch and stays off. What the person switched on elsewhere stays.
update google_calendar set ai_edit = false where is_own and not is_extra;
-- the values of a routine as the AI added it: its undo takes back only that, unchanged
alter table routine add column ai_made jsonb;
