-- Questions harness did not ask, apart from the failures (TASK-0324).
--
-- provider_calls.result and provider_call_days.result gain skipped: no call was made, and error holds the reason. Until
-- now these were recorded as errors. They can be told apart by the texts harness itself writes for them: no running
-- server holds the workspace (dead code, TASK-0274), and a repository or worktree the provider has no index for, asked
-- or remembered (TASK-0103). Everything else stays as it is, as do the days whose raw calls are no longer kept.
--
-- The rows being moved are marked skipped:<former result> until their days are counted over; none are left marked.
UPDATE provider_calls SET result = 'skipped:' || result
WHERE result <> 'skipped'
  AND timeout = 0
  AND (error = provider || ': no running server holds the workspace; a later sync reads the dead code'
       OR substr(error, 1, length('this repository is not known to ' || provider || ' ('))
           = 'this repository is not known to ' || provider || ' ('
       OR substr(error, 1, length('this worktree is not indexed by ' || provider || ' ('))
           = 'this worktree is not indexed by ' || provider || ' (');

INSERT INTO provider_call_days(provider, kind, day, result, calls, items, response_bytes, duration_ms, last_at)
SELECT provider, capability, substr(at, 1, 10), 'skipped', COUNT(*), SUM(items), SUM(response_bytes), SUM(duration_ms), MAX(at)
FROM provider_calls
WHERE result LIKE 'skipped:%'
GROUP BY provider, capability, substr(at, 1, 10)
ON CONFLICT(provider, kind, day, result) DO UPDATE SET
    calls = calls + excluded.calls,
    items = items + excluded.items,
    response_bytes = response_bytes + excluded.response_bytes,
    duration_ms = duration_ms + excluded.duration_ms,
    last_at = MAX(last_at, excluded.last_at);

-- the former result's days without them; its last call is the latest one left, when the raw calls still hold one
UPDATE provider_call_days SET
    calls = provider_call_days.calls - moved.calls,
    items = provider_call_days.items - moved.items,
    response_bytes = provider_call_days.response_bytes - moved.response_bytes,
    duration_ms = provider_call_days.duration_ms - moved.duration_ms,
    last_at = COALESCE(
        (SELECT MAX(kept.at) FROM provider_calls kept
         WHERE kept.provider = provider_call_days.provider AND kept.capability = provider_call_days.kind
           AND substr(kept.at, 1, 10) = provider_call_days.day AND kept.result = provider_call_days.result),
        provider_call_days.last_at)
FROM (SELECT provider, capability, substr(at, 1, 10) AS day, substr(result, 9) AS result, COUNT(*) AS calls,
             SUM(items) AS items, SUM(response_bytes) AS response_bytes, SUM(duration_ms) AS duration_ms
      FROM provider_calls
      WHERE result LIKE 'skipped:%'
      GROUP BY provider, capability, substr(at, 1, 10), substr(result, 9)) AS moved
WHERE provider_call_days.provider = moved.provider
  AND provider_call_days.kind = moved.capability
  AND provider_call_days.day = moved.day
  AND provider_call_days.result = moved.result;

DELETE FROM provider_call_days WHERE calls <= 0;

UPDATE provider_calls SET result = 'skipped' WHERE result LIKE 'skipped:%';
