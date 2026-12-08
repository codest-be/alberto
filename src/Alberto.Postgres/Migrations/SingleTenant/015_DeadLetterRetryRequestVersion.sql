-- Alberto DCB Event Store – 015 Dead-Letter Retry Request Version (Single-Tenant)
--
-- retry_request_version counts the marks for retry a dead letter has had. A retry claim
-- remembers the value it was made on, and abandoning the claim clears retry_requested only
-- when the value is unchanged, so a mark made while the claim was held survives a failed retry.

ALTER TABLE $schema_prefix$alberto_dead_letter_events
    ADD COLUMN IF NOT EXISTS retry_request_version bigint NOT NULL DEFAULT 0;
