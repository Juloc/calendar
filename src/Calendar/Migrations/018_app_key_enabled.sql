-- A key is switched off by deleting it: nothing ever set the enabled flag, so it is gone (a flag nothing sets is a false promise).
alter table app_key drop column enabled;
