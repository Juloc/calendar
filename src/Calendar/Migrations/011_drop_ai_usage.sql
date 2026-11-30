-- The AI calls are counted by the base now (table ai_calls, base migration web/004_ai_usage); calendar's own count is not read any more.
drop table ai_usage;
