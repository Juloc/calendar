-- The one-time export of calendar's areas and tasks for the todo app (docs/DECISIONS.md, "Tasks leave calendar").
-- Read only: one SELECT, no table is changed. It prints one JSON document; todo imports it on its admin page.
-- Never in it: tokens, keys, Google ids (the source reference of a task read from Google Tasks is left out),
-- the planning state (minutes done, skip count).
--
-- Run against the old calendar 0.2.0 database, only with the owner's go, for example:
--   docker exec -i <db container> psql -U postgres -d postgres -X -A -t -q -v ON_ERROR_STOP=1 < scripts/export-tasks.sql > calendar-tasks.json
-- The file holds the owner's data: keep it out of every repository.

select jsonb_pretty(jsonb_build_object(
  'version', 1,
  'exportedAt', to_char(now() at time zone 'utc', 'YYYY-MM-DD"T"HH24:MI:SS"Z"'),
  'people', coalesce((
    select jsonb_agg(jsonb_build_object('id', u.id, 'name', u.name) order by u.name)
    from users u
    where exists (select 1 from task t where t.user_id = u.id) or exists (select 1 from area a where a.user_id = u.id)
  ), '[]'::jsonb),
  'areas', coalesce((
    select jsonb_agg(jsonb_build_object('id', a.id, 'personId', a.user_id, 'name', a.name, 'hue', a.hue) order by a.user_id, lower(a.name))
    from area a
  ), '[]'::jsonb),
  'tasks', coalesce((
    select jsonb_agg(jsonb_strip_nulls(jsonb_build_object(
      'id', t.id,
      'personId', t.user_id,
      'areaId', t.area_id,
      'title', t.title,
      'note', t.note,
      'minutes', t.minutes,
      'minPartMinutes', t.min_part_minutes,
      'splittable', t.splittable,
      'dueOn', t.due_on,
      'notBefore', t.not_before,
      'priority', t.priority,
      'state', t.state,
      'source', t.source,
      'sourceApp', t.source_app,
      'sourceRef', case when t.source = 'app' then t.source_ref end,      -- a Google task id never leaves
      'doneAt', t.done_at,
      'createdAt', t.created_at,
      'updatedAt', t.updated_at
    )) order by t.user_id, t.created_at)
    from task t
  ), '[]'::jsonb)
));
