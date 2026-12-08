-- Alberto DCB Event Store – 014 Dead-Letter Dismissed (Single-Tenant)
--
-- dismissed_at is when an operator dismissed the dead letter: it stays in the table and is
-- visible, but the retry loop never claims it until it is marked for retry on its own, which
-- clears the column. NULL means not dismissed, so every existing row keeps its behaviour.

ALTER TABLE $schema_prefix$alberto_dead_letter_events
    ADD COLUMN IF NOT EXISTS dismissed_at timestamptz NULL;
