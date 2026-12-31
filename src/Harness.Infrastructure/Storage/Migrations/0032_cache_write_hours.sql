-- Cache writes for one hour apart from those for five minutes, and marked price estimates (TASK-0335).
--
-- cache_write_1h is the part of cache_write written for one hour, which has its own, higher price. Usage read before
-- does not say, so it stays 0 there: it is counted and priced as before, at the 5-minute rate.
ALTER TABLE agent_usage ADD COLUMN cache_write_1h INTEGER NOT NULL DEFAULT 0;
ALTER TABLE agent_sessions ADD COLUMN cache_write_1h_tokens INTEGER NOT NULL DEFAULT 0;

-- cost_estimates: JSON [{"model","priced_as"}], the models in cost_usd that took another model's price; '' when none.
ALTER TABLE agent_sessions ADD COLUMN cost_estimates TEXT NOT NULL DEFAULT '';

-- A cost computed before does not say whether it is an estimate, so none is shown until the next sync, or the next look
-- at the task in harness ui, computes it again from agent_usage.
UPDATE agent_sessions SET cost_usd = NULL;
