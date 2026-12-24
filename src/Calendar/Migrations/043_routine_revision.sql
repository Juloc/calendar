-- Every change of a routine (its values, a pause, a delete and their undo) counts up; an undo offer carries the number after its change and does nothing once it moved on (ARCHITECTURE 4.9).
alter table routine add column revision int not null default 1;
