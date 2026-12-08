-- Alberto DCB Event Store – 014 Drop Tenant Leases (Multi-Tenant)
--
-- alberto_tenant_leases, alberto_tenant_assignments, alberto_save_checkpoint_if_lease_held
--   Dropped. Nothing in Alberto ever wrote either table: work is divided per processor through
--   alberto_processor_leases, in both tenancy modes, and the control loop only ever fences on
--   the processor lease. The tenant-lease fence therefore rejected every write it saw.
--   The single-tenant set never created any of the three, so this script has no twin there.
--   The tables' indexes go with them.

DROP FUNCTION IF EXISTS $schema_prefix$alberto_save_checkpoint_if_lease_held(TEXT, TEXT, TEXT, BIGINT);
DROP TABLE IF EXISTS $schema_prefix$alberto_tenant_leases;
DROP TABLE IF EXISTS $schema_prefix$alberto_tenant_assignments;
