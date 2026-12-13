-- The planner follows a changed routine title: a block that only got a new title is recorded as "rename" in the list of changes (undo puts the old title back).
alter table plan_change drop constraint plan_change_action_check;
alter table plan_change add constraint plan_change_action_check check (action in ('create', 'move', 'remove', 'rename'));
