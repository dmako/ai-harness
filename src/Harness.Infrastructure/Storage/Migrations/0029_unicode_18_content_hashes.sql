-- Memory content hashes under Unicode 18.0.0 (TASK-0269).
--
-- content_hash is MemoryText.Hash: SHA-256 of the normalized content, whose lowercasing uses the
-- Unicode tables in Harness.Core/Memory/UnicodeCharacters.cs (scripts/unicode_tables.py). Moving the
-- tables from Unicode 17.0.0 to 18.0.0 lowercases characters new in 18.0.0, so a statement holding
-- one hashes differently: recompute the hashes of memories and pending proposals with
-- harness_memory_hash (MemoryText.Hash, registered by MigrationRunner), so duplicate detection and
-- shared knowledge merges keep matching. Rows whose hash is unchanged are not written. OR IGNORE
-- keeps the old hash of a row whose new hash would equal another current memory's (or pending
-- proposal's) in the same type and scope: the two stay apart as they were.
UPDATE OR IGNORE memories SET content_hash = harness_memory_hash(content)
WHERE content_hash <> harness_memory_hash(content);

UPDATE OR IGNORE memory_proposals SET content_hash = harness_memory_hash(content)
WHERE status = 'pending' AND content_hash <> harness_memory_hash(content);
