-- Review of milestone 4: one hidden fixed source per person and app (parallel first calls could make two).
delete from fixed_source f where kind = 'app' and exists (select 1 from fixed_source g where g.user_id = f.user_id and g.kind = 'app' and g.title = f.title and g.id < f.id);
create unique index fixed_source_one_app on fixed_source (user_id, title) where kind = 'app';
