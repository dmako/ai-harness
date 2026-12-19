-- Per-provider call statistics (TASK-0265).
--
-- provider_calls.result: how a call turned out, one of items (answered with items), truncated
-- (more than the limit), empty, not_found, error, timeout, or ok (a call harness makes itself,
-- such as a workspace load, that answers without items). kind is the capability, or for the
-- calls harness makes itself harness:<what> (harness:workspace.load, harness:complexity, ...).
ALTER TABLE provider_calls ADD COLUMN result TEXT NOT NULL DEFAULT '';

UPDATE provider_calls SET result = CASE
    WHEN timeout <> 0 THEN 'timeout'
    WHEN error IS NOT NULL AND (lower(error) LIKE '%not found%' OR lower(error) LIKE '%no symbol%'
        OR lower(error) LIKE '%could not find%' OR lower(error) LIKE '%does not exist%') THEN 'not_found'
    WHEN error IS NOT NULL THEN 'error'
    WHEN items > 0 THEN 'items'
    ELSE 'empty'
END;

-- provider_call_days: the calls of each day (UTC) per provider, kind and result, kept for a year
-- whatever other providers' traffic pushes out of provider_calls; duration_ms and the other sums
-- give the averages, provider_calls the percentiles and the recent calls.
CREATE TABLE provider_call_days (
    provider       TEXT NOT NULL,
    kind           TEXT NOT NULL,
    day            TEXT NOT NULL,            -- yyyy-MM-dd (UTC)
    result         TEXT NOT NULL,
    calls          INTEGER NOT NULL,
    items          INTEGER NOT NULL,
    response_bytes INTEGER NOT NULL,
    duration_ms    INTEGER NOT NULL,
    last_at        TEXT NOT NULL,
    PRIMARY KEY (provider, kind, day, result)
) STRICT, WITHOUT ROWID;

-- the calls recorded before: their days as far back as provider_calls still held them
INSERT INTO provider_call_days(provider, kind, day, result, calls, items, response_bytes, duration_ms, last_at)
SELECT provider, capability, substr(at, 1, 10), result, COUNT(*), SUM(items), SUM(response_bytes), SUM(duration_ms), MAX(at)
FROM provider_calls
GROUP BY provider, capability, substr(at, 1, 10), result;

CREATE INDEX provider_calls_provider_id ON provider_calls(provider, id);
