-- The length a claim asked for, in .NET ticks (100 ns), which every update renews its lease by (TASK-0343).
--
-- NULL for no claim, and for one made before, which is renewed by the default 2 hours: its length cannot be told from
-- claimed_at and lease_until, which updates have moved since.
ALTER TABLE tasks ADD COLUMN lease_ticks INTEGER;
