-- The mark of a routine (ARCHITECTURE 4.8): one of the ten category colours and a symbol of the app's list. Empty: the app gives a fixed one when it reads.
alter table routine add column colour smallint check (colour between 0 and 9);
alter table routine add column icon text;
