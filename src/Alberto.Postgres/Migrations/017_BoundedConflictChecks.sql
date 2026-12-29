-- Alberto DCB Event Store – 017 Bounded Conflict Checks (Multi-Tenant)
--
-- Two of the DCB conflict checks read far more than the answer needs, under the append lock:
--
--   all tags (_v3, _v6)       read every row of every listed tag after the expected position,
--                             sorted them and counted distinct tags per position. A boundary
--                             pairing a rare tag with a busy one paid for the busy one.
--   types AND any tag (_v4)   bounded the tag scan by the expected position but not the type
--                             probe, so a plan that hashes or starts from the types read every
--                             event of those types since position zero.
--
-- All tags now drives from the rarest tag in range, chosen by alberto_pick_all_tags_driver as the
-- reads do (002), probes the other tags per candidate and stops at the first match. The one shape
-- this makes slower is a boundary whose tags are all busy, never meet on one event, and whose
-- expected position is thousands of events old: about twice the time. Types AND any
-- tag gains the bound on both sides and is otherwise unchanged: forcing it to start from the tags
-- was measured too, and loses badly when the type is the rare side.
--
-- One result changes. DcbQuery keeps a tag listed twice, and the all-tags check compared the
-- number of distinct tags with the length of the list, so a boundary such as (a, a) never
-- conflicted. It does now, as the matching read already does. Every other boundary reports the
-- same position as before.
--
-- The originals (_v3, _v4, _v6), kept for replicas on builds before 011, become wrappers over
-- their _lean twins that read the written rows back. The checks therefore exist once per shape.
-- alberto_append_events has none of these checks and is untouched, in both forms.

-- ============================================================
-- alberto_append_events_v3_lean
-- ============================================================

CREATE OR REPLACE FUNCTION $schema_prefix$alberto_append_events_v3_lean(
    p_tenant_id VARCHAR(100),
    p_events JSONB,
    p_dcb_types VARCHAR(500)[] DEFAULT NULL,
    p_dcb_all_tags VARCHAR(500)[] DEFAULT NULL,
    p_expected_position BIGINT DEFAULT NULL
)
RETURNS TABLE (
    global_position BIGINT,
    created_at TIMESTAMPTZ
) AS $$
DECLARE
    v_conflict_position BIGINT;
    v_driver            VARCHAR(500);
    v_last_position     BIGINT;
    v_positions         BIGINT[];
    v_created_at        TIMESTAMPTZ[];
BEGIN
    IF p_expected_position IS NOT NULL THEN
        IF p_dcb_types IS NOT NULL AND array_length(p_dcb_types, 1) > 0 THEN
            SELECT etp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_type_positions etp
            WHERE etp.tenant_id = p_tenant_id
              AND etp.event_type = ANY(p_dcb_types)
              AND etp.global_position > p_expected_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: event type found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        END IF;

        IF p_dcb_all_tags IS NOT NULL AND array_length(p_dcb_all_tags, 1) > 0 THEN
            v_driver := $schema_prefix$alberto_pick_all_tags_driver(p_tenant_id, p_dcb_all_tags, p_expected_position, 16);

            SELECT tp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_tag_positions tp
            WHERE tp.tenant_id = p_tenant_id
              AND tp.tag = v_driver
              AND tp.global_position > p_expected_position
              AND NOT EXISTS (
                  SELECT 1 FROM unnest(array_remove(p_dcb_all_tags, v_driver)) AS other(tag)
                  WHERE NOT EXISTS (
                      SELECT 1 FROM $schema_prefix$alberto_event_tag_positions x
                      WHERE x.tenant_id = p_tenant_id
                        AND x.tag = other.tag
                        AND x.global_position = tp.global_position
                  )
              )
            ORDER BY tp.global_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: all event tags found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        END IF;
    END IF;

    WITH parsed AS MATERIALIZED (
        SELECT
            COALESCE((elem->>'event_id')::UUID, gen_random_uuid())              AS ev_id,
            (elem->>'event_type')::VARCHAR(500)                                 AS ev_type,
            ARRAY(SELECT jsonb_array_elements_text(
                COALESCE(elem->'event_tags', '[]'::JSONB)))::VARCHAR(500)[]     AS ev_tags,
            COALESCE(elem->'event_data',     '{}'::JSONB)                       AS ev_data,
            COALESCE(elem->'event_metadata', '{}'::JSONB)                       AS ev_meta,
            now()                                                                AS ev_created_at,
            ord
        FROM jsonb_array_elements(p_events) WITH ORDINALITY AS t(elem, ord)
    ),
    inserted AS (
        INSERT INTO $schema_prefix$alberto_events
            (tenant_id, event_id, event_type, event_tags, event_data, event_metadata, created_at)
        SELECT p_tenant_id, ev_id, ev_type, ev_tags, ev_data, ev_meta, ev_created_at
        FROM parsed
        ORDER BY ord
        RETURNING $schema_prefix$alberto_events.*
    ),
    type_ins AS (
        INSERT INTO $schema_prefix$alberto_event_type_positions (tenant_id, event_type, global_position)
        SELECT p_tenant_id, i.event_type, i.global_position FROM inserted AS i
    ),
    tag_ins AS (
        INSERT INTO $schema_prefix$alberto_event_tag_positions (tenant_id, tag, global_position)
        SELECT p_tenant_id, UNNEST(i.event_tags) AS tag, i.global_position FROM inserted AS i
    )
    -- Each inserted row is paired with its input element through event_id (unique), and
    -- both arrays are built in input order (p.ord), so row n of the result is element n of
    -- p_events by construction. parsed is MATERIALIZED so a generated event_id is evaluated
    -- once and the join sees the same value the insert stored.
    SELECT array_agg(i.global_position ORDER BY p.ord),
           array_agg(i.created_at      ORDER BY p.ord),
           MAX(i.global_position)
    INTO v_positions, v_created_at, v_last_position
    FROM inserted AS i
    JOIN parsed AS p ON p.ev_id = i.event_id;

    IF v_last_position IS NOT NULL THEN
        PERFORM pg_notify('$schema$_events', v_last_position::TEXT);
        RETURN QUERY
        SELECT r.global_position, r.created_at
        FROM unnest(v_positions, v_created_at) WITH ORDINALITY AS r(global_position, created_at, n)
        ORDER BY r.n;
    END IF;
END;
$$ LANGUAGE plpgsql;

-- ============================================================
-- alberto_append_events_v4_lean
-- ============================================================

CREATE OR REPLACE FUNCTION $schema_prefix$alberto_append_events_v4_lean(
    p_tenant_id VARCHAR(100),
    p_events JSONB,
    p_dcb_types VARCHAR(500)[] DEFAULT NULL,
    p_dcb_tags VARCHAR(500)[] DEFAULT NULL,
    p_expected_position BIGINT DEFAULT NULL
)
RETURNS TABLE (
    global_position BIGINT,
    created_at TIMESTAMPTZ
) AS $$
DECLARE
    v_conflict_position BIGINT;
    v_last_position     BIGINT;
    v_positions         BIGINT[];
    v_created_at        TIMESTAMPTZ[];
    v_has_types BOOLEAN := p_dcb_types IS NOT NULL AND array_length(p_dcb_types, 1) > 0;
    v_has_tags  BOOLEAN := p_dcb_tags  IS NOT NULL AND array_length(p_dcb_tags,  1) > 0;
BEGIN
    IF p_expected_position IS NOT NULL THEN
        IF v_has_types AND v_has_tags THEN
            -- Intersect: conflict only when an event matches BOTH a listed type AND a listed tag.
            -- Driven from the tag index and bounded by the expected position, then probing the
            -- type index per candidate. The probe repeats the bound: without it a plan
            -- that starts from the type reads that type from position zero.
            SELECT tp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_tag_positions tp
            WHERE tp.tenant_id = p_tenant_id
              AND tp.tag = ANY(p_dcb_tags)
              AND tp.global_position > p_expected_position
              AND EXISTS (
                  SELECT 1 FROM $schema_prefix$alberto_event_type_positions etp
                  WHERE etp.tenant_id = p_tenant_id
                    AND etp.event_type = ANY(p_dcb_types)
                    AND etp.global_position = tp.global_position
                    AND etp.global_position > p_expected_position
              )
            ORDER BY tp.global_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: event matching types AND tags found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        ELSIF v_has_types THEN
            SELECT etp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_type_positions etp
            WHERE etp.tenant_id = p_tenant_id
              AND etp.event_type = ANY(p_dcb_types)
              AND etp.global_position > p_expected_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: event type found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        ELSIF v_has_tags THEN
            SELECT etagp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_tag_positions etagp
            WHERE etagp.tenant_id = p_tenant_id
              AND etagp.tag = ANY(p_dcb_tags)
              AND etagp.global_position > p_expected_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: event tag found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        END IF;
    END IF;

    WITH parsed AS MATERIALIZED (
        SELECT
            COALESCE((elem->>'event_id')::UUID, gen_random_uuid())              AS ev_id,
            (elem->>'event_type')::VARCHAR(500)                                 AS ev_type,
            ARRAY(SELECT jsonb_array_elements_text(
                COALESCE(elem->'event_tags', '[]'::JSONB)))::VARCHAR(500)[]     AS ev_tags,
            COALESCE(elem->'event_data',     '{}'::JSONB)                       AS ev_data,
            COALESCE(elem->'event_metadata', '{}'::JSONB)                       AS ev_meta,
            now()                                                                AS ev_created_at,
            ord
        FROM jsonb_array_elements(p_events) WITH ORDINALITY AS t(elem, ord)
    ),
    inserted AS (
        INSERT INTO $schema_prefix$alberto_events
            (tenant_id, event_id, event_type, event_tags, event_data, event_metadata, created_at)
        SELECT p_tenant_id, ev_id, ev_type, ev_tags, ev_data, ev_meta, ev_created_at
        FROM parsed
        ORDER BY ord
        RETURNING $schema_prefix$alberto_events.*
    ),
    type_ins AS (
        INSERT INTO $schema_prefix$alberto_event_type_positions (tenant_id, event_type, global_position)
        SELECT p_tenant_id, i.event_type, i.global_position FROM inserted AS i
    ),
    tag_ins AS (
        INSERT INTO $schema_prefix$alberto_event_tag_positions (tenant_id, tag, global_position)
        SELECT p_tenant_id, UNNEST(i.event_tags) AS tag, i.global_position FROM inserted AS i
    )
    -- Each inserted row is paired with its input element through event_id (unique), and
    -- both arrays are built in input order (p.ord), so row n of the result is element n of
    -- p_events by construction. parsed is MATERIALIZED so a generated event_id is evaluated
    -- once and the join sees the same value the insert stored.
    SELECT array_agg(i.global_position ORDER BY p.ord),
           array_agg(i.created_at      ORDER BY p.ord),
           MAX(i.global_position)
    INTO v_positions, v_created_at, v_last_position
    FROM inserted AS i
    JOIN parsed AS p ON p.ev_id = i.event_id;

    IF v_last_position IS NOT NULL THEN
        PERFORM pg_notify('$schema$_events', v_last_position::TEXT);
        RETURN QUERY
        SELECT r.global_position, r.created_at
        FROM unnest(v_positions, v_created_at) WITH ORDINALITY AS r(global_position, created_at, n)
        ORDER BY r.n;
    END IF;
END;
$$ LANGUAGE plpgsql;

-- ============================================================
-- alberto_append_events_v6_lean
-- ============================================================

CREATE OR REPLACE FUNCTION $schema_prefix$alberto_append_events_v6_lean(
    p_tenant_id VARCHAR(100),
    p_events JSONB,
    p_dcb_types VARCHAR(500)[] DEFAULT NULL,
    p_dcb_all_tags VARCHAR(500)[] DEFAULT NULL,
    p_expected_position BIGINT DEFAULT NULL
)
RETURNS TABLE (
    global_position BIGINT,
    created_at TIMESTAMPTZ
) AS $$
DECLARE
    v_conflict_position BIGINT;
    v_driver            VARCHAR(500);
    v_last_position     BIGINT;
    v_positions         BIGINT[];
    v_created_at        TIMESTAMPTZ[];
    v_has_types BOOLEAN := p_dcb_types    IS NOT NULL AND array_length(p_dcb_types,    1) > 0;
    v_has_tags  BOOLEAN := p_dcb_all_tags IS NOT NULL AND array_length(p_dcb_all_tags, 1) > 0;
BEGIN
    IF p_expected_position IS NOT NULL THEN
        IF v_has_types AND v_has_tags THEN
            v_driver := $schema_prefix$alberto_pick_all_tags_driver(p_tenant_id, p_dcb_all_tags, p_expected_position, 16);

            SELECT tp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_tag_positions tp
            WHERE tp.tenant_id = p_tenant_id
              AND tp.tag = v_driver
              AND tp.global_position > p_expected_position
              AND EXISTS (
                  SELECT 1 FROM $schema_prefix$alberto_event_type_positions etp
                  WHERE etp.tenant_id = p_tenant_id
                    AND etp.event_type = ANY(p_dcb_types)
                    AND etp.global_position = tp.global_position
                    AND etp.global_position > p_expected_position
              )
              AND NOT EXISTS (
                  SELECT 1 FROM unnest(array_remove(p_dcb_all_tags, v_driver)) AS other(tag)
                  WHERE NOT EXISTS (
                      SELECT 1 FROM $schema_prefix$alberto_event_tag_positions x
                      WHERE x.tenant_id = p_tenant_id
                        AND x.tag = other.tag
                        AND x.global_position = tp.global_position
                  )
              )
            ORDER BY tp.global_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: event matching types AND all tags found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        ELSIF v_has_types THEN
            SELECT etp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_type_positions etp
            WHERE etp.tenant_id = p_tenant_id
              AND etp.event_type = ANY(p_dcb_types)
              AND etp.global_position > p_expected_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: event type found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        ELSIF v_has_tags THEN
            v_driver := $schema_prefix$alberto_pick_all_tags_driver(p_tenant_id, p_dcb_all_tags, p_expected_position, 16);

            SELECT tp.global_position INTO v_conflict_position
            FROM $schema_prefix$alberto_event_tag_positions tp
            WHERE tp.tenant_id = p_tenant_id
              AND tp.tag = v_driver
              AND tp.global_position > p_expected_position
              AND NOT EXISTS (
                  SELECT 1 FROM unnest(array_remove(p_dcb_all_tags, v_driver)) AS other(tag)
                  WHERE NOT EXISTS (
                      SELECT 1 FROM $schema_prefix$alberto_event_tag_positions x
                      WHERE x.tenant_id = p_tenant_id
                        AND x.tag = other.tag
                        AND x.global_position = tp.global_position
                  )
              )
            ORDER BY tp.global_position
            LIMIT 1;

            IF v_conflict_position IS NOT NULL THEN
                RAISE EXCEPTION 'DCB conflict: all event tags found at position %', v_conflict_position
                    USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT;
            END IF;
        END IF;
    END IF;

    WITH parsed AS MATERIALIZED (
        SELECT
            COALESCE((elem->>'event_id')::UUID, gen_random_uuid())              AS ev_id,
            (elem->>'event_type')::VARCHAR(500)                                 AS ev_type,
            ARRAY(SELECT jsonb_array_elements_text(
                COALESCE(elem->'event_tags', '[]'::JSONB)))::VARCHAR(500)[]     AS ev_tags,
            COALESCE(elem->'event_data',     '{}'::JSONB)                       AS ev_data,
            COALESCE(elem->'event_metadata', '{}'::JSONB)                       AS ev_meta,
            now()                                                                AS ev_created_at,
            ord
        FROM jsonb_array_elements(p_events) WITH ORDINALITY AS t(elem, ord)
    ),
    inserted AS (
        INSERT INTO $schema_prefix$alberto_events
            (tenant_id, event_id, event_type, event_tags, event_data, event_metadata, created_at)
        SELECT p_tenant_id, ev_id, ev_type, ev_tags, ev_data, ev_meta, ev_created_at
        FROM parsed
        ORDER BY ord
        RETURNING $schema_prefix$alberto_events.*
    ),
    type_ins AS (
        INSERT INTO $schema_prefix$alberto_event_type_positions (tenant_id, event_type, global_position)
        SELECT p_tenant_id, i.event_type, i.global_position FROM inserted AS i
    ),
    tag_ins AS (
        INSERT INTO $schema_prefix$alberto_event_tag_positions (tenant_id, tag, global_position)
        SELECT p_tenant_id, UNNEST(i.event_tags) AS tag, i.global_position FROM inserted AS i
    )
    -- Each inserted row is paired with its input element through event_id (unique), and
    -- both arrays are built in input order (p.ord), so row n of the result is element n of
    -- p_events by construction. parsed is MATERIALIZED so a generated event_id is evaluated
    -- once and the join sees the same value the insert stored.
    SELECT array_agg(i.global_position ORDER BY p.ord),
           array_agg(i.created_at      ORDER BY p.ord),
           MAX(i.global_position)
    INTO v_positions, v_created_at, v_last_position
    FROM inserted AS i
    JOIN parsed AS p ON p.ev_id = i.event_id;

    IF v_last_position IS NOT NULL THEN
        PERFORM pg_notify('$schema$_events', v_last_position::TEXT);
        RETURN QUERY
        SELECT r.global_position, r.created_at
        FROM unnest(v_positions, v_created_at) WITH ORDINALITY AS r(global_position, created_at, n)
        ORDER BY r.n;
    END IF;
END;
$$ LANGUAGE plpgsql;

-- ============================================================
-- The originals, over the lean family
-- ============================================================

CREATE OR REPLACE FUNCTION $schema_prefix$alberto_append_events_v3(
    p_tenant_id VARCHAR(100),
    p_events JSONB,
    p_dcb_types VARCHAR(500)[] DEFAULT NULL,
    p_dcb_all_tags VARCHAR(500)[] DEFAULT NULL,
    p_expected_position BIGINT DEFAULT NULL
)
RETURNS TABLE (
    global_position BIGINT,
    event_id UUID,
    event_type VARCHAR(500),
    event_tags VARCHAR(500)[],
    event_data JSONB,
    event_metadata JSONB,
    created_at TIMESTAMPTZ
) AS $$
DECLARE
    v_positions BIGINT[];
BEGIN
    -- Its own statement: the rows the append writes are visible only to statements after it.
    SELECT array_agg(a.global_position ORDER BY a.n) INTO v_positions
    FROM $schema_prefix$alberto_append_events_v3_lean(p_tenant_id, p_events, p_dcb_types, p_dcb_all_tags, p_expected_position)
        WITH ORDINALITY AS a(global_position, created_at, n);

    RETURN QUERY
    SELECT e.global_position, e.event_id, e.event_type, e.event_tags, e.event_data, e.event_metadata, e.created_at
    FROM unnest(v_positions) WITH ORDINALITY AS r(global_position, n)
    JOIN $schema_prefix$alberto_events e ON e.global_position = r.global_position
    ORDER BY r.n;
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION $schema_prefix$alberto_append_events_v4(
    p_tenant_id VARCHAR(100),
    p_events JSONB,
    p_dcb_types VARCHAR(500)[] DEFAULT NULL,
    p_dcb_tags VARCHAR(500)[] DEFAULT NULL,
    p_expected_position BIGINT DEFAULT NULL
)
RETURNS TABLE (
    global_position BIGINT,
    event_id UUID,
    event_type VARCHAR(500),
    event_tags VARCHAR(500)[],
    event_data JSONB,
    event_metadata JSONB,
    created_at TIMESTAMPTZ
) AS $$
DECLARE
    v_positions BIGINT[];
BEGIN
    -- Its own statement: the rows the append writes are visible only to statements after it.
    SELECT array_agg(a.global_position ORDER BY a.n) INTO v_positions
    FROM $schema_prefix$alberto_append_events_v4_lean(p_tenant_id, p_events, p_dcb_types, p_dcb_tags, p_expected_position)
        WITH ORDINALITY AS a(global_position, created_at, n);

    RETURN QUERY
    SELECT e.global_position, e.event_id, e.event_type, e.event_tags, e.event_data, e.event_metadata, e.created_at
    FROM unnest(v_positions) WITH ORDINALITY AS r(global_position, n)
    JOIN $schema_prefix$alberto_events e ON e.global_position = r.global_position
    ORDER BY r.n;
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION $schema_prefix$alberto_append_events_v6(
    p_tenant_id VARCHAR(100),
    p_events JSONB,
    p_dcb_types VARCHAR(500)[] DEFAULT NULL,
    p_dcb_all_tags VARCHAR(500)[] DEFAULT NULL,
    p_expected_position BIGINT DEFAULT NULL
)
RETURNS TABLE (
    global_position BIGINT,
    event_id UUID,
    event_type VARCHAR(500),
    event_tags VARCHAR(500)[],
    event_data JSONB,
    event_metadata JSONB,
    created_at TIMESTAMPTZ
) AS $$
DECLARE
    v_positions BIGINT[];
BEGIN
    -- Its own statement: the rows the append writes are visible only to statements after it.
    SELECT array_agg(a.global_position ORDER BY a.n) INTO v_positions
    FROM $schema_prefix$alberto_append_events_v6_lean(p_tenant_id, p_events, p_dcb_types, p_dcb_all_tags, p_expected_position)
        WITH ORDINALITY AS a(global_position, created_at, n);

    RETURN QUERY
    SELECT e.global_position, e.event_id, e.event_type, e.event_tags, e.event_data, e.event_metadata, e.created_at
    FROM unnest(v_positions) WITH ORDINALITY AS r(global_position, n)
    JOIN $schema_prefix$alberto_events e ON e.global_position = r.global_position
    ORDER BY r.n;
END;
$$ LANGUAGE plpgsql;
