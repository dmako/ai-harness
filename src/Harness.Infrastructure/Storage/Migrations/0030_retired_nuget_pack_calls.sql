-- The retired nuget pack's provider calls (TASK-0276).
--
-- The built-in NuGet provider (TASK-0268) took over the provider name nuget from the retired nuget pack (the
-- DimonSmart.NugetMcpServer MCP server), so the pack's calls showed as the built-in provider's. The built-in provider
-- shipped in the same release as migration 0029: a nuget call recorded before 0029 was applied is the pack's, as is a
-- call of a kind the built-in provider never serves (it serves only the package capabilities below).
DELETE FROM provider_calls
WHERE provider = 'nuget'
  AND (capability NOT IN ('package.search', 'package.info', 'package.types', 'package.type_definition', 'package.skills')
       OR at < (SELECT applied_at FROM schema_migrations WHERE version = 29));

-- The days before the upgrade's are the pack's alone; the upgrade's own day is counted again from the built-in
-- provider's calls left above.
DELETE FROM provider_call_days
WHERE provider = 'nuget'
  AND (kind NOT IN ('package.search', 'package.info', 'package.types', 'package.type_definition', 'package.skills')
       OR day <= (SELECT substr(applied_at, 1, 10) FROM schema_migrations WHERE version = 29));

INSERT INTO provider_call_days(provider, kind, day, result, calls, items, response_bytes, duration_ms, last_at)
SELECT provider, capability, substr(at, 1, 10), result, COUNT(*), SUM(items), SUM(response_bytes), SUM(duration_ms), MAX(at)
FROM provider_calls
WHERE provider = 'nuget'
  AND substr(at, 1, 10) = (SELECT substr(applied_at, 1, 10) FROM schema_migrations WHERE version = 29)
GROUP BY provider, capability, substr(at, 1, 10), result;
