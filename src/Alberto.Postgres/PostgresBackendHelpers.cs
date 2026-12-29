using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Alberto.Postgres;

/// <summary>
/// Shared read/append helpers for the single-tenant and multi-tenant PostgreSQL
/// backends. Centralising this logic ensures that the two implementations cannot
/// drift from each other on:
/// <list type="bullet">
/// <item>The stream query-shape decision tree — 11 branches selecting one <c>alberto_read_*</c>
/// function (tenancy is a parameter, not a fork). Branch order is load-bearing: the
/// <c>RequiresAllTags</c> family must be tested before the wildcard family and before the
/// plain-exact fallthrough, or an all-tags query with types selects the wrong function.</item>
/// <item>The 3-flag append-function-name matrix (wildcard / all-tags / intersect).</item>
/// <item>The full append path: lock acquisition, SQL, parameter binding, conflict catch.</item>
/// <item>The positions and stable-head barrier queries (identical SQL for both paths).</item>
/// <item>The column-ordinal snapshot and per-row event deserialisation.</item>
/// <item>The JSON serialisation of events sent to the append functions.</item>
/// </list>
/// </summary>
internal static class PostgresBackendHelpers
{
    // ---------------------------------------------------------------------------
    // Append function-name resolution
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Resolves the PostgreSQL append function name from the three query-shape flags.
    /// <para>
    /// Naming convention (applies equally to single-tenant and multi-tenant variants —
    /// the multi-tenant functions accept an additional leading <c>p_tenant_id</c>
    /// parameter but carry the same suffix):
    /// </para>
    /// <list type="bullet">
    /// <item><c>alberto_append_events</c>   — any-tag union boundary</item>
    /// <item><c>…_v3</c>                   — all-tags union boundary</item>
    /// <item><c>…_v4</c>                   — any-tag intersect boundary</item>
    /// <item><c>…_v6</c>                   — all-tags intersect boundary</item>
    /// </list>
    /// <para>
    /// <c>_v2</c> and <c>_v5</c> were the wildcard-boundary variants and are gone; migration 024
    /// drops them. The numbering keeps its gaps rather than renumbering, so a version in a log
    /// line or an old plan still means what it meant.
    /// </para>
    /// <para>
    /// The names returned carry a <c>_lean</c> suffix: migration 011's twins of the four above,
    /// returning only <c>global_position</c> and <c>created_at</c>. The unsuffixed originals
    /// stay for replicas on earlier builds. Since 017 the last three of them call their lean
    /// twins, so only a change to the any-tag union check still belongs in both families.
    /// </para>
    /// </summary>
    internal static string ResolveAppendFunctionName(bool useAllTags, bool useIntersect)
        => useIntersect
            ? (useAllTags ? "alberto_append_events_v6_lean" : "alberto_append_events_v4_lean")
            : (useAllTags ? "alberto_append_events_v3_lean" : "alberto_append_events_lean");

    // ---------------------------------------------------------------------------
    // Stream query builder — the single decision tree for both tenancy paths
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Builds the SQL for a stream query. The 9-branch decision tree exists exactly
    /// once here; callers differ only in the <paramref name="tenanted"/> flag.
    /// <para>
    /// When <paramref name="tenanted"/> is <see langword="true"/>, <c>@p_tenant_id</c>
    /// is prepended as the first argument to every function call. Function names are
    /// shared between the tenanted and untenanted paths — only the parameter list
    /// changes. (The all-tenants stream, <c>alberto_read_all_global</c>, is a separate
    /// one-liner on <see cref="PostgresTenantEventStoreBackend"/> and is not routed
    /// through this tree.)
    /// </para>
    /// </summary>
    internal static string BuildStreamQuery(SchemaQualifier schema, DcbQuery query, bool tenanted)
    {
        var t = tenanted ? "@p_tenant_id, " : "";

        if (query.IsEmpty)
            return $"SELECT * FROM {schema.Function("alberto_read_all")}({t}@p_after_position, @p_limit)";

        if (query.HasTypesOnly)
            return $"SELECT * FROM {schema.Function("alberto_read_by_types")}({t}@p_types, @p_after_position, @p_limit)";

        if (query.RequiresAllTags)
        {
            if (query.HasTagsOnly)
                return $"SELECT * FROM {schema.Function("alberto_read_by_all_tags")}({t}@p_tags, @p_after_position, @p_limit)";

            if (query.IntersectsTypesAndTags)
                return $"SELECT * FROM {schema.Function("alberto_read_by_types_and_all_tags")}({t}@p_types, @p_tags, @p_after_position, @p_limit)";

            return $"SELECT * FROM {schema.Function("alberto_read_by_types_or_all_tags")}({t}@p_types, @p_tags, @p_after_position, @p_limit)";
        }

        if (query.HasTagsOnly)
            return $"SELECT * FROM {schema.Function("alberto_read_by_tags")}({t}@p_tags, @p_after_position, @p_limit)";

        if (query.IntersectsTypesAndTags)
            return $"SELECT * FROM {schema.Function("alberto_read_by_types_and_tags")}({t}@p_types, @p_tags, @p_after_position, @p_limit)";

        return $"SELECT * FROM {schema.Function("alberto_read_by_types_or_tags")}({t}@p_types, @p_tags, @p_after_position, @p_limit)";
    }

    // ---------------------------------------------------------------------------
    // Stream parameter binder
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Adds all parameters for a stream query command. When <paramref name="tenantId"/>
    /// is non-null, <c>p_tenant_id</c> is added first. The remaining parameters are
    /// identical for both the tenanted and untenanted paths.
    /// </summary>
    internal static void AddStreamParameters(
        NpgsqlCommand cmd, DcbQuery query, string? tenantId, long afterPosition, int? limit)
    {
        if (tenantId is not null)
            cmd.Parameters.AddWithValue("p_tenant_id", tenantId);

        cmd.Parameters.AddWithValue("p_after_position", afterPosition);
        cmd.Parameters.AddWithValue("p_limit", limit.HasValue ? limit.Value : DBNull.Value);

        if (query.Types.Count > 0)
            cmd.Parameters.AddWithValue("p_types", query.Types.Select(t => t.Id).ToArray());

        if (query.Tags.Count > 0)
            cmd.Parameters.AddWithValue("p_tags", query.Tags.Select(t => t.Value).ToArray());
    }

    // ---------------------------------------------------------------------------
    // Append SQL builder
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Builds the SQL for an append function call. When <paramref name="tenanted"/>
    /// is <see langword="true"/>, <c>@p_tenant_id</c> is prepended as the first argument.
    /// </summary>
    internal static string BuildAppendSql(
        SchemaQualifier schema, string functionName, bool tenanted, bool useAllTags)
    {
        var t = tenanted ? "@p_tenant_id, " : "";
        return useAllTags
            ? $"SELECT * FROM {schema.Function(functionName)}({t}@p_events, @p_dcb_types, @p_dcb_all_tags, @p_expected_position)"
            : $"SELECT * FROM {schema.Function(functionName)}({t}@p_events, @p_dcb_types, @p_dcb_tags, @p_expected_position)";
    }

    // ---------------------------------------------------------------------------
    // Advisory-lock acquisition
    // ---------------------------------------------------------------------------

    // pg_current_xact_id() gives the append its transaction id before the append function draws a
    // global_position. The head relies on that order: a position visible as drawn belongs to a
    // transaction older than the snapshot that saw it (see GetPositionWindowAsync).
    private const string AppendLockSql = "SELECT pg_advisory_xact_lock(hashtextextended(@lock_key, 0)), pg_current_xact_id()";

    /// <summary>
    /// Acquires a transaction-scoped advisory lock keyed by <paramref name="lockKey"/>.
    /// The lock is held until the transaction commits or rolls back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The key is hashed with <c>hashtextextended</c>, not <c>hashtext</c>. That is the whole
    /// point of this method's shape and it is worth being explicit about, because the
    /// alternative is not wrong so much as quietly insufficient.
    /// </para>
    /// <para>
    /// The append lock is what serializes the DCB conflict check: two appends whose boundaries
    /// could overlap must not evaluate that check concurrently, so they must agree on a lock.
    /// The corollary is that two appends which could <em>not</em> overlap should take
    /// <em>different</em> locks — that is where multi-tenant append throughput comes from, since
    /// the key is <c>alberto-append:{schema}:{tenantId}</c>.
    /// </para>
    /// <para>
    /// The earlier form, <c>pg_advisory_xact_lock(1, hashtext(key))</c>, fixed classid at 1, so
    /// every distinct key had to fit in <c>hashtext</c>'s 32-bit output. Collisions there are not
    /// a correctness problem — a shared lock over-serializes, it never under-serializes — but
    /// they are invisible and they scale badly: by the birthday bound, P(some pair of tenants
    /// collides) ≈ 1 − exp(−n²/2³³), which is roughly 0.6% at 10k tenants, 10% at 30k, and 50% at
    /// 77k. The symptom is two unrelated tenants' appends serializing against each other with no
    /// error, no log line, and nothing in application telemetry to point at it — a throughput
    /// cliff on the headline feature that gets worse as the deployment grows.
    /// </para>
    /// <para>
    /// <c>hashtextextended</c> returns <c>bigint</c>, which suits the single-argument lock form
    /// and moves the same bound to 2⁶⁴: under 1 in 10¹⁰ for a million tenants.
    /// </para>
    /// <para>
    /// Moving to the single-argument form puts append locks in the same namespace as the
    /// migration lock (<c>hashtext('alberto:migrate')</c> in <see cref="PostgresMigrator"/>),
    /// which the two-argument form had kept separate. That is not a regression: the migration
    /// lock is one fixed value, so an append key would have to hash to exactly it — a 2⁻⁶⁴ event
    /// — and the consequence if it ever did is an append waiting behind a schema migration,
    /// which is what you would want anyway.
    /// </para>
    /// </remarks>
    internal static async Task AcquireAppendLockAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string lockKey, CancellationToken cancellationToken)
    {
        await using var lockCmd = new NpgsqlCommand(AppendLockSql, connection, transaction);
        lockCmd.Parameters.AddWithValue("lock_key", lockKey);
        await lockCmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // ---------------------------------------------------------------------------
    // Shared append path (lock → SQL → parameters → execute → read)
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Full append path: acquires the advisory lock, builds and executes the append
    /// SQL, and returns the resulting event envelopes.
    /// <para>
    /// <paramref name="lockKey"/> must be pre-computed by the caller — single-tenant
    /// uses <c>alberto-append:{schema}</c>; multi-tenant uses
    /// <c>alberto-append:{schema}:{tenantId}</c> so concurrent appends to different
    /// tenants proceed in parallel.
    /// </para>
    /// <para>
    /// When <paramref name="tenantId"/> is non-null the call is in multi-tenant mode:
    /// <c>@p_tenant_id</c> is added as the first SQL parameter and forwarded to
    /// <see cref="ReadEvent"/> so the returned envelopes carry the correct tenant.
    /// When <paramref name="tenantId"/> is null the single-tenant path is used.
    /// </para>
    /// </summary>
    internal static async Task<IReadOnlyCollection<IEventEnvelope>> AppendCoreAsync(
        NpgsqlConnection connection,
        SchemaQualifier schema,
        string lockKey,
        string? tenantId,
        List<IEventToPersist> eventsList,
        DcbQuery? dcbQuery,
        long? expectedPosition,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<IEventEnvelope>, AppendTransaction, CancellationToken, Task>? inTransaction = null)
    {
        var useAllTagsFunction = dcbQuery?.RequiresAllTags == true;
        var useIntersect = dcbQuery?.IntersectsTypesAndTags == true;

        // Resolve the append function name from the 2-flag matrix via the shared
        // helper — single-tenant and multi-tenant use the same name set so they
        // cannot drift independently.
        var functionName = ResolveAppendFunctionName(
            useAllTags: useAllTagsFunction, useIntersect: useIntersect);

        var sql = BuildAppendSql(schema, functionName, tenanted: tenantId is not null, useAllTagsFunction);

        return await ExecuteAppendAsync(
            sql, connection, lockKey, tenantId,
            eventsList, dcbQuery, expectedPosition,
            useAllTagsFunction, cancellationToken, inTransaction);
    }

    // ---------------------------------------------------------------------------
    // Append command execution
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Executes an append command and builds the resulting event envelopes.
    /// When <paramref name="tenantId"/> is non-null, <c>@p_tenant_id</c> is added as
    /// the first parameter and stamped on the returned envelopes.
    /// <para>
    /// The <c>_lean</c> append functions (migration 011) return only what the database decides,
    /// <c>global_position</c> and <c>created_at</c>, one row per input event in input order;
    /// everything else is taken from the events that were sent (codest-be/alberto#269).
    /// <see cref="IEventEnvelope.EventData"/> is therefore the caller's payload rather than
    /// the jsonb re-rendering a read returns: equal as JSON, which is what that property
    /// promises.
    /// </para>
    /// </summary>
    private static async Task<IReadOnlyCollection<IEventEnvelope>> ExecuteAppendAsync(
        string sql,
        NpgsqlConnection connection,
        string lockKey,
        string? tenantId,
        List<IEventToPersist> eventsList,
        DcbQuery? dcbQuery,
        long? expectedPosition,
        bool useAllTagsFunction,
        CancellationToken cancellationToken,
        Func<IReadOnlyList<IEventEnvelope>, AppendTransaction, CancellationToken, Task>? inTransaction)
    {
        // #1 Write-skew fix: serialize appends for this (schema[, tenant]) with a
        // transaction-scoped advisory lock so the DCB conflict-check inside the
        // append function and the subsequent insert happen atomically. Without it,
        // two concurrent appends can both pass the "no event after expectedPosition"
        // check and both commit, violating the boundary.
        //
        // Lock and append go out as one batch with no explicit transaction: a batch ends in a
        // single Sync, so Postgres runs it as one implicit transaction that commits at that
        // Sync. The lock is therefore held for server time only. With BEGIN / lock / append /
        // COMMIT as separate round trips it was held across two network round trips, which
        // is what capped same-store append throughput (benchmarks/README.md, Concurrency).
        // This relies on Npgsql's default of no error barriers between batch commands.
        //
        // With inTransaction the transaction is explicit instead, so the callback runs inside it with
        // the lock still held; the lock is then held for the callback's time as well.
        await using var transaction = inTransaction is null
            ? null
            : await connection.BeginTransactionAsync(cancellationToken);
        await using var batch = new NpgsqlBatch(connection, transaction);

        var lockCmd = new NpgsqlBatchCommand(AppendLockSql);
        lockCmd.Parameters.AddWithValue("lock_key", lockKey);
        batch.BatchCommands.Add(lockCmd);

        var cmd = new NpgsqlBatchCommand(sql);
        batch.BatchCommands.Add(cmd);

        // BuildEventsJson uses Utf8JsonWriter.WriteRawValue so the caller-supplied
        // event_data JSON is written verbatim — no JsonDocument.Parse / ArrayPool leak.
        var eventsJson = BuildEventsJson(eventsList);

        if (tenantId is not null)
            cmd.Parameters.AddWithValue("p_tenant_id", tenantId);

        cmd.Parameters.Add(new NpgsqlParameter("p_events", NpgsqlDbType.Jsonb) { Value = eventsJson });

        if (dcbQuery != null && expectedPosition.HasValue)
        {
            cmd.Parameters.AddWithValue("p_dcb_types",
                dcbQuery.Types.Count > 0 ? dcbQuery.Types.Select(t => t.Id).ToArray() : DBNull.Value);

            if (useAllTagsFunction)
            {
                cmd.Parameters.AddWithValue("p_dcb_all_tags",
                    dcbQuery.Tags.Count > 0 ? dcbQuery.Tags.Select(t => t.Value).ToArray() : DBNull.Value);
            }
            else
            {
                cmd.Parameters.AddWithValue("p_dcb_tags",
                    dcbQuery.Tags.Count > 0 ? dcbQuery.Tags.Select(t => t.Value).ToArray() : DBNull.Value);
            }

            cmd.Parameters.AddWithValue("p_expected_position", expectedPosition.Value);
        }
        else
        {
            cmd.Parameters.AddWithValue("p_dcb_types", DBNull.Value);

            if (useAllTagsFunction)
                cmd.Parameters.AddWithValue("p_dcb_all_tags", DBNull.Value);
            else
                cmd.Parameters.AddWithValue("p_dcb_tags", DBNull.Value);

            cmd.Parameters.AddWithValue("p_expected_position", DBNull.Value);
        }

        var results = new List<IEventEnvelope>();
        try
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);

            // Skip the lock statement's result set; the append's rows follow it.
            await reader.NextResultAsync(cancellationToken);

            var positionOrdinal = reader.GetOrdinal("global_position");
            var createdAtOrdinal = reader.GetOrdinal("created_at");
            while (await reader.ReadAsync(cancellationToken))
            {
                if (results.Count == eventsList.Count)
                    throw RowCountMismatch(eventsList.Count);

                var sent = eventsList[results.Count];
                results.Add(new EventEnvelope
                {
                    Id = sent.Id,
                    TenantId = tenantId,
                    GlobalPosition = reader.GetInt64(positionOrdinal),
                    // The version comes from the stored _version:N tag, as ReadEvent derives it.
                    EventType = new EventType(sent.EventType.Id, EventVersionTag.ParseFromTags(sent.Tags)),
                    // Copied, not aliased: mutating the appended collections must not change
                    // an envelope that stands for what is stored.
                    Tags = sent.Tags.ToArray(),
                    EventData = sent.EventData,
                    Metadata = new Dictionary<string, string>(sent.Metadata),
                    CreatedAt = reader.GetFieldValue<DateTimeOffset>(createdAtOrdinal)
                });
            }

            if (results.Count != eventsList.Count)
                throw RowCountMismatch(eventsList.Count);
        }
        catch (PostgresException ex) when (ex.SqlState == "P0001" && ex.Message.Contains("DCB conflict"))
        {
            throw ToConflictException(ex, dcbQuery, expectedPosition);
        }

        if (transaction is not null)
        {
            await inTransaction!(results, new AppendTransaction(connection, transaction), cancellationToken);
            await ThrowIfTransactionAbortedAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return results;
    }

    // Committing an aborted Postgres transaction rolls it back without an error, so a callback that
    // swallowed a database error would make the append look durable. Any statement in an aborted
    // transaction fails with 25P02, which surfaces it before the commit.
    private static async Task ThrowIfTransactionAbortedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var probe = new NpgsqlCommand("SELECT 1", connection, transaction);
        try
        {
            await probe.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InFailedSqlTransaction)
        {
            throw new InvalidOperationException(
                "An inline projection left the append transaction aborted, so the append was rolled back. " +
                "A projection running in the append transaction must not swallow database errors.", ex);
        }
    }

    private static InvalidOperationException RowCountMismatch(int sent) =>
        new($"The append function returned a different number of rows than the {sent} events sent.");

    /// <summary>
    /// Turns the server's <c>P0001</c> conflict into a <see cref="DcbConflictException"/> that
    /// carries the position, the expected position and the query.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two of the three are already here: the append that raised the conflict was given
    /// <paramref name="expectedPosition"/> and <paramref name="dcbQuery"/>, and neither is
    /// changed by the round trip. Only the conflicting position is genuinely the server's to
    /// report, because it is the outcome of the boundary check rather than an input to it —
    /// and the append functions return no rows when they raise, so the message is the one
    /// channel it comes back on.
    /// </para>
    /// <para>
    /// The server's own wording is kept in the composed message rather than replaced. It names
    /// which arm of the boundary matched — "event tag matching prefix", "event matching types
    /// AND all tags" — and that is not derivable from the query, since the same query reaches
    /// different <c>alberto_append_*</c> functions depending on its tag-match and composition
    /// modes. <see cref="ConflictMessage"/> is where the coupling to that wording lives, and
    /// <c>DcbConflictDetailTests</c> pins the SQL side of it.
    /// </para>
    /// </remarks>
    private static DcbConflictException ToConflictException(
        PostgresException ex, DcbQuery? dcbQuery, long? expectedPosition)
    {
        // A conflict can only be raised on an append that supplied both, so the fallbacks are
        // unreachable in practice; they exist so a future call shape cannot produce a null ref.
        var query = dcbQuery ?? DcbQuery.Empty;
        var expected = expectedPosition ?? -1;

        var detail = ConflictMessage.Detail(ex.MessageText);

        // Migration 004 attaches the conflict position to PostgresException.Hint as a bare
        // decimal integer (v_conflict_position::TEXT), which Npgsql surfaces here without any
        // prose that could drift.  HINT is used rather than DETAIL because Npgsql redacts
        // Detail by default (it returns a "[Detail redacted...]" placeholder unless the consumer
        // sets "Include Error Detail=true", which Alberto cannot require).  Hint is not
        // redacted.  Try the structured field first; fall back to prose-parsing MessageText for
        // backward compatibility with databases that have not yet run migration 004 and still
        // raise without HINT.
        var conflicting = ConflictMessage.TryParseStructuredHint(ex.Hint, out var structuredPos)
            ? structuredPos
            : ConflictMessage.TryParsePosition(ex.MessageText, out var parsed) ? parsed : -1;

        return new DcbConflictException(
            $"DCB conflict: {detail} (expected position was {expected}, query {query})",
            conflicting, expected, query, ex);
    }

    /// <summary>
    /// Reads the two pieces of a <c>RAISE EXCEPTION</c> raised by the <c>alberto_append_*</c>
    /// functions, whose message is always <c>DCB conflict: {detail} found at position {n}</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Migration 004 attaches the conflict position to the <c>HINT</c> error field
    /// (<c>USING ERRCODE = 'P0001', HINT = v_conflict_position::TEXT</c>) so Npgsql surfaces
    /// it via <c>PostgresException.Hint</c> without any prose that could silently drift.
    /// <c>DETAIL</c> was rejected: Npgsql redacts <c>PostgresException.Detail</c> by default
    /// (returning a placeholder sentence) unless the consumer sets <c>Include Error Detail=true</c>,
    /// which Alberto cannot require — the flag is global and would expose row data from
    /// constraint violations on the same data source.  <c>Hint</c> is not redacted.
    /// <see cref="TryParseStructuredHint"/> reads that field; it is the primary path on any
    /// database that has run migration 004.
    /// </para>
    /// <para>
    /// <see cref="TryParsePosition"/> parses the prose <c>MessageText</c> and exists only for
    /// backward compatibility with databases that predate migration 004 and therefore raise
    /// without a <c>HINT</c> field.  It is called only when <c>Hint</c> is absent or
    /// unparseable.  Both members degrade rather than throw on an unrecognised input, because
    /// losing a position is not worth turning a conflict — which callers retry — into a parse
    /// failure.
    /// </para>
    /// </remarks>
    internal static class ConflictMessage
    {
        private const string Prefix = "DCB conflict: ";
        private const string PositionMarker = "found at position ";

        /// <summary>
        /// The part after <c>DCB conflict: </c>, or the whole message if that prefix is absent.
        /// </summary>
        internal static string Detail(string? message) =>
            string.IsNullOrEmpty(message)
                ? "event matching the query exists after the expected position"
                : message.StartsWith(Prefix, StringComparison.Ordinal)
                    ? message[Prefix.Length..]
                    : message;

        /// <summary>
        /// Reads the conflict position from the structured <c>HINT</c> field set by migration
        /// 004.  The field contains a bare decimal integer (<c>v_conflict_position::TEXT</c>),
        /// nothing else.  Returns <c>false</c> when the field is absent or not a plain integer,
        /// which is the expected result for any database that has not yet run migration 004.
        /// <c>HINT</c> is used rather than <c>DETAIL</c> because Npgsql redacts
        /// <c>PostgresException.Detail</c> by default; <c>Hint</c> is not redacted.
        /// </summary>
        internal static bool TryParseStructuredHint(string? hint, out long position)
        {
            position = -1;

            if (string.IsNullOrEmpty(hint))
                return false;

            if (!long.TryParse(hint, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return false;

            position = parsed;
            return true;
        }

        /// <summary>
        /// The position after <c>found at position </c>, if the message is in the expected shape.
        /// </summary>
        internal static bool TryParsePosition(string? message, out long position)
        {
            position = -1;

            if (string.IsNullOrEmpty(message))
                return false;

            var start = message.LastIndexOf(PositionMarker, StringComparison.Ordinal);
            if (start < 0)
                return false;

            var digits = message.AsSpan(start + PositionMarker.Length);

            var end = 0;
            while (end < digits.Length && char.IsAsciiDigit(digits[end]))
                end++;

            if (end == 0 ||
                !long.TryParse(digits[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                return false;

            position = parsed;
            return true;
        }
    }

    // ---------------------------------------------------------------------------
    // Shared position and stable-head queries
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Returns the global positions of the next <paramref name="windowSize"/> events after
    /// <paramref name="afterPosition"/>.
    /// This query targets the raw <c>alberto_events</c> table and is not tenant-scoped;
    /// the same implementation serves both the single-tenant and multi-tenant paths.
    /// </summary>
    internal static async Task<IReadOnlyList<long>> GetPositionsAsync(
        SchemaQualifier schema, NpgsqlDataSource dataSource,
        long afterPosition, int windowSize, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            $"SELECT global_position FROM {schema.Table("alberto_events")} " +
            "WHERE global_position > @after ORDER BY global_position LIMIT @limit",
            connection);
        cmd.Parameters.AddWithValue("after", afterPosition);
        cmd.Parameters.AddWithValue("limit", windowSize);
        var positions = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            positions.Add(reader.GetInt64(0));
        return positions;
    }

    /// <summary>
    /// The horizon's <see cref="TransactionHorizon.NextToStart"/>: a transaction id no transaction that
    /// drew a position at or below the snapshot's last position can have reached (codest-be/alberto#294).
    /// The snapshot's xmax is not one: Postgres sets it to the newest completed xid plus one, so an open
    /// append whose xid is newer than every completed one sits at or above it, outside xmin and the
    /// running set too, and a gap it drew was proven permanent in the very snapshot that saw it. The
    /// append takes its xid before it draws a position, and the statement takes its own xid after its
    /// snapshot, so every such transaction's xid is below the statement's. Taking an xid costs one, so
    /// the statement takes it only when the window <c>w</c> has a gap, the only time the head reads the
    /// bound; otherwise it reports xmax.
    /// </summary>
    private const string NextToStartSql =
        "CASE WHEN (SELECT count(*) FROM w) < (SELECT COALESCE(max(global_position), @after) FROM w) - @after " +
        "THEN pg_current_xact_id()::TEXT::BIGINT ELSE pg_snapshot_xmax(s)::TEXT::BIGINT END";

    /// <summary>
    /// <see cref="GetPositionsAsync"/> plus the transaction horizon of the snapshot the positions were
    /// read in and the last position it saw, in one statement so all come from the same snapshot (<c>pg_current_snapshot()</c> is
    /// the statement's snapshot). See <see cref="NextToStartSql"/> for the horizon's upper bound.
    /// </summary>
    internal static async Task<HeadWindow> GetPositionWindowAsync(
        SchemaQualifier schema, NpgsqlDataSource dataSource,
        long afterPosition, int windowSize, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "WITH w AS MATERIALIZED (" +
            $"SELECT global_position FROM {schema.Table("alberto_events")} " +
            "WHERE global_position > @after ORDER BY global_position LIMIT @limit) " +
            $"SELECT pg_snapshot_xmin(s)::TEXT::BIGINT, {NextToStartSql}, " +
            "ARRAY(SELECT global_position FROM w ORDER BY global_position), " +
            $"(SELECT COALESCE(max(global_position), 0) FROM {schema.Table("alberto_events")}) " +
            "FROM pg_current_snapshot() s",
            connection);
        cmd.Parameters.AddWithValue("after", afterPosition);
        cmd.Parameters.AddWithValue("limit", windowSize);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new HeadWindow(reader.GetFieldValue<long[]>(2), new TransactionHorizon(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(3)));
    }

    /// <summary>
    /// The head's whole poll in one statement and one snapshot (codest-be/alberto#268): the window
    /// and horizon of <see cref="GetPositionWindowAsync"/>, the stable-head barrier of
    /// <see cref="GetStableHeadAsync"/> over that window, and the last position of each event type in
    /// it, which lets a processor whose types are all absent skip its read. The window now reads the
    /// heap for <c>event_type</c> and <c>pg_xact_id</c>, which the separate barrier query read for the
    /// same rows anyway. See <see cref="GetStableHeadAsync"/> for the <c>::TEXT::BIGINT</c> cast.
    /// </summary>
    internal static async Task<HeadSnapshot> GetHeadSnapshotAsync(
        SchemaQualifier schema, NpgsqlDataSource dataSource,
        bool barrier, long afterPosition, int windowSize, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "WITH w AS MATERIALIZED (" +
            $"SELECT global_position, event_type, pg_xact_id FROM {schema.Table("alberto_events")} " +
            "WHERE global_position > @after ORDER BY global_position LIMIT @limit) " +
            $"SELECT pg_snapshot_xmin(s)::TEXT::BIGINT, {NextToStartSql}, " +
            "ARRAY(SELECT global_position FROM w ORDER BY global_position), " +
            $"(SELECT COALESCE(max(global_position), 0) FROM {schema.Table("alberto_events")}), " +
            "(SELECT min(global_position) FROM w WHERE @barrier AND pg_xact_id IS NOT NULL " +
            "AND pg_xact_id >= pg_snapshot_xmin(s)::TEXT::BIGINT), " +
            "ARRAY(SELECT event_type FROM w GROUP BY event_type ORDER BY event_type), " +
            "ARRAY(SELECT max(global_position) FROM w GROUP BY event_type ORDER BY event_type) " +
            "FROM pg_current_snapshot() s",
            connection);
        cmd.Parameters.AddWithValue("after", afterPosition);
        cmd.Parameters.AddWithValue("limit", windowSize);
        cmd.Parameters.AddWithValue("barrier", barrier);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var window = new HeadWindow(reader.GetFieldValue<long[]>(2),
            new TransactionHorizon(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(3)));
        var stableHead = reader.IsDBNull(4) ? long.MaxValue : reader.GetInt64(4) - 1;
        var types = reader.GetFieldValue<string[]>(5);
        var lasts = reader.GetFieldValue<long[]>(6);
        var lastOfType = new Dictionary<string, long>(types.Length, StringComparer.Ordinal);
        for (var i = 0; i < types.Length; i++)
            lastOfType[types[i]] = lasts[i];
        return new HeadSnapshot(window, stableHead, lastOfType);
    }

    /// <summary>
    /// Returns the highest global position that is fully stable (every inserting
    /// transaction has committed and predates every in-flight transaction).
    /// Returns <see cref="long.MaxValue"/> when the barrier is disabled or when all
    /// visible events are stable.
    /// <para>
    /// The head may safely advance through the contiguous prefix of events whose
    /// inserting transaction has committed and is older than every currently
    /// in-flight transaction (<c>pg_snapshot_xmin</c>). We find the FIRST position
    /// after <paramref name="afterPosition"/> that is NOT yet stable (committed but
    /// younger than the oldest running transaction) and clamp the head just below it.
    /// This holds the head below a committed event an open transaction could precede, but
    /// it can stop exactly on a gap an open append drew (multi-tenant appends lock per tenant
    /// and draw from one sequence concurrently), so it does not prove a gap permanent: the
    /// head does that with <see cref="GetPositionWindowAsync"/>'s horizon. Rows with
    /// <c>NULL pg_xact_id</c> predate migration 008 and are always stable. Ascending
    /// index scan from the head — stops at the first non-stable row (the recent tail),
    /// so it stays cheap even when a long-running transaction pins xmin.
    /// </para>
    /// <para>
    /// <paramref name="upToPosition"/> is what keeps it cheap in the opposite, healthy case.
    /// With no non-stable row to stop at, an unbounded scan reads every event after
    /// <paramref name="afterPosition"/>; a head catching up from position 0 asks once per
    /// window, which made start-up quadratic in the size of the log (about 170 ms per call
    /// at two million events). Bounded to the window the head just read, it is a primary-key
    /// range scan of at most one window.
    /// </para>
    /// <para>
    /// The <c>::TEXT::BIGINT</c> double-cast is REQUIRED and must not be "simplified"
    /// to <c>::BIGINT</c>: <c>pg_snapshot_xmin</c> returns <c>xid8</c>, and PostgreSQL
    /// has no direct <c>xid8→bigint</c> cast (fails at runtime with "cannot cast type
    /// xid8 to bigint"). It is a single per-query STABLE scalar used as an index scan
    /// bound, so the text round-trip is evaluated once per call, not per row —
    /// negligible cost.
    /// </para>
    /// <para>
    /// This implementation is shared by both the single-tenant and multi-tenant paths;
    /// the subscription axis is always global-position-ordered, never tenant-scoped.
    /// </para>
    /// </summary>
    internal static async Task<long> GetStableHeadAsync(
        SchemaQualifier schema, NpgsqlDataSource dataSource,
        bool enabled, long afterPosition, long upToPosition, CancellationToken cancellationToken)
    {
        if (!enabled)
            return long.MaxValue;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            $"SELECT global_position FROM {schema.Table("alberto_events")} " +
            "WHERE global_position > @after AND global_position <= @upTo " +
            "AND pg_xact_id IS NOT NULL " +
            "AND pg_xact_id >= pg_snapshot_xmin(pg_current_snapshot())::TEXT::BIGINT " +
            "ORDER BY global_position ASC LIMIT 1",
            connection);
        cmd.Parameters.AddWithValue("after", afterPosition);
        cmd.Parameters.AddWithValue("upTo", upToPosition);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is long firstNonStable ? firstNonStable - 1 : long.MaxValue;
    }

    // ---------------------------------------------------------------------------
    // Column ordinal snapshot
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Pre-resolved ordinals for an event result set, obtained once after
    /// <see cref="NpgsqlCommand.ExecuteReaderAsync(System.Threading.CancellationToken)"/> returns and before the read
    /// loop starts. Eliminates one <see cref="NpgsqlDataReader.GetOrdinal"/> string
    /// lookup per column per row.
    /// </summary>
    internal readonly struct EventColumnOrdinals
    {
        public readonly int GlobalPosition;
        /// <summary>
        /// Ordinal of the <c>tenant_id</c> column, or <c>-1</c> when the result
        /// set does not include that column (single-tenant reads and all append results).
        /// </summary>
        public readonly int TenantId;
        public readonly int EventId;
        public readonly int EventType;
        public readonly int EventTags;
        public readonly int EventData;
        public readonly int EventMetadata;
        public readonly int CreatedAt;

        internal EventColumnOrdinals(NpgsqlDataReader reader, bool includeTenantId)
        {
            GlobalPosition = reader.GetOrdinal("global_position");
            TenantId = includeTenantId ? reader.GetOrdinal("tenant_id") : -1;
            EventId = reader.GetOrdinal("event_id");
            EventType = reader.GetOrdinal("event_type");
            EventTags = reader.GetOrdinal("event_tags");
            EventData = reader.GetOrdinal("event_data");
            EventMetadata = reader.GetOrdinal("event_metadata");
            CreatedAt = reader.GetOrdinal("created_at");
        }
    }

    // ---------------------------------------------------------------------------
    // Row deserialisation
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Materialises one <see cref="IEventEnvelope"/> from the reader's current row
    /// using pre-resolved ordinals.
    /// </summary>
    /// <param name="reader">A reader positioned at a valid row.</param>
    /// <param name="ord">Ordinals resolved before the read loop.</param>
    /// <param name="tenantId">
    /// Explicit tenant id override, used by the multi-tenant append path: the
    /// append function return set does not include a <c>tenant_id</c> column, so
    /// the caller passes the tenant it is appending for.  Ignored when
    /// <see cref="EventColumnOrdinals.TenantId"/> is not <c>-1</c>.
    /// </param>
    internal static IEventEnvelope ReadEvent(
        NpgsqlDataReader reader,
        in EventColumnOrdinals ord,
        string? tenantId = null)
    {
        var globalPosition = reader.GetInt64(ord.GlobalPosition);
        var effectiveTenantId = ord.TenantId >= 0 ? reader.GetString(ord.TenantId) : tenantId;
        var eventId = reader.GetGuid(ord.EventId);
        var eventType = reader.GetString(ord.EventType);
        var eventTags = reader.GetFieldValue<string[]>(ord.EventTags);
        var eventData = reader.GetString(ord.EventData);
        var eventMetadata = reader.GetString(ord.EventMetadata);
        // TIMESTAMPTZ maps natively to DateTimeOffset in Npgsql — no SpecifyKind fix-up needed.
        var createdAt = reader.GetFieldValue<DateTimeOffset>(ord.CreatedAt);

        // Nearly every event carries no metadata, which jsonb always renders as "{}".
        IReadOnlyDictionary<string, string> metadata = eventMetadata == "{}"
            ? ReadOnlyDictionary<string, string>.Empty
            : JsonSerializer.Deserialize(eventMetadata, AlbertoPostgresJsonContext.Default.DictionaryStringString) ?? [];

        // Parse the schema version from the reserved _version:N tag via the shared helper.
        // Events written before versioning was introduced carry no such tag and default to v1.
        var schemaVersion = EventVersionTag.ParseFromRawTags(eventTags);

        // EventTag.FromStorage skips the validation regex — tags stored in the
        // DB are already valid by construction (validated at write time).
        var tags = new EventTag[eventTags.Length];
        for (var i = 0; i < tags.Length; i++)
            tags[i] = EventTag.FromStorage(eventTags[i]);

        return new EventEnvelope
        {
            Id = eventId,
            TenantId = effectiveTenantId,
            GlobalPosition = globalPosition,
            EventType = new EventType(eventType, schemaVersion),
            Tags = tags,
            EventData = eventData,
            Metadata = metadata,
            CreatedAt = createdAt
        };
    }

    // ---------------------------------------------------------------------------
    // Shared read loop
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Executes <paramref name="cmd"/>, resolves column ordinals once, and reads
    /// all rows into a list.
    /// </summary>
    /// <param name="cmd">A command that has already been fully parameterised.</param>
    /// <param name="includeTenantId">
    /// <see langword="true"/> when the result set includes a <c>tenant_id</c> column
    /// (multi-tenant stream queries); <see langword="false"/> otherwise.
    /// </param>
    /// <param name="tenantId">
    /// Passed through to <see cref="ReadEvent"/> as the override tenant id.
    /// Only relevant when <paramref name="includeTenantId"/> is <see langword="false"/>
    /// and the caller knows which tenant the rows belong to (multi-tenant append).
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    internal static async Task<List<IEventEnvelope>> ReadEventsAsync(
        NpgsqlCommand cmd,
        bool includeTenantId,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var results = new List<IEventEnvelope>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var ord = new EventColumnOrdinals(reader, includeTenantId);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(ReadEvent(reader, in ord, tenantId));
        return results;
    }

    /// <summary>
    /// Streaming counterpart of <see cref="ReadEventsAsync"/>: opens a connection, runs the command
    /// <paramref name="bind"/> prepares and yields each row as the reader produces it, so the result
    /// is never held in memory. The connection stays open until enumeration ends or is disposed.
    /// </summary>
    internal static async IAsyncEnumerable<IEventEnvelope> StreamEventsAsync(
        NpgsqlDataSource dataSource,
        string sql,
        Action<NpgsqlCommand> bind,
        bool includeTenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(sql, connection);
        bind(cmd);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var ord = new EventColumnOrdinals(reader, includeTenantId);
        while (await reader.ReadAsync(cancellationToken))
            yield return ReadEvent(reader, in ord, null);
    }

    /// <summary>The statement behind <see cref="ReadAllOfTypesAsync"/>, separate so tests can EXPLAIN it.</summary>
    internal static string ReadAllOfTypesSql(SchemaQualifier schema, bool tenanted) =>
        $"SELECT e.global_position, {(tenanted ? "e.tenant_id, " : "")}e.event_id, e.event_type, e.event_tags, " +
        "e.event_data, e.event_metadata, e.created_at " +
        "FROM unnest(@types::text[]) AS t(event_type) " +
        "CROSS JOIN LATERAL (" +
        $"SELECT p.global_position FROM {schema.Table("alberto_event_type_positions")} p " +
        "WHERE p.event_type = t.event_type AND p.global_position > @after " +
        "ORDER BY p.global_position LIMIT @limit) p " +
        $"JOIN {schema.Table("alberto_events")} e ON e.global_position = p.global_position " +
        "ORDER BY e.global_position LIMIT @limit";

    /// <summary>
    /// Reads events of <paramref name="eventTypes"/> across the whole log, in position order.
    /// Driven from <c>alberto_event_type_positions</c>: one ordered range scan per type, each
    /// stopping at <paramref name="limit"/>, then a primary-key join to <c>alberto_events</c>.
    /// The cost follows the matching events, not every event after the checkpoint. Single-tenant
    /// uses the primary key (event_type, global_position); multi-tenant the index from 010.
    /// </summary>
    internal static async Task<IReadOnlyCollection<IEventEnvelope>> ReadAllOfTypesAsync(
        SchemaQualifier schema,
        NpgsqlDataSource dataSource,
        bool tenanted,
        IReadOnlySet<string> eventTypes,
        long afterPosition,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(ReadAllOfTypesSql(schema, tenanted), connection);

        cmd.Parameters.AddWithValue("after", afterPosition);
        cmd.Parameters.AddWithValue("types", eventTypes.ToArray());
        cmd.Parameters.Add(new NpgsqlParameter("limit", NpgsqlTypes.NpgsqlDbType.Integer) { Value = limit });

        return await ReadEventsAsync(cmd, includeTenantId: tenanted, tenantId: null, cancellationToken);
    }

    // ---------------------------------------------------------------------------
    // JSON serialisation for append
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Serialises <paramref name="events"/> to the JSON array expected by the
    /// <c>alberto_append_events*</c> PostgreSQL functions.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="Utf8JsonWriter"/> with <c>WriteRawValue</c>
    /// for the <c>event_data</c> field, which writes the caller-supplied JSON string
    /// verbatim without parsing it into an intermediate <see cref="JsonDocument"/>.
    /// This avoids the <see cref="System.Buffers.ArrayPool{T}"/> rental leak that
    /// occurred when <c>JsonDocument.Parse(…).RootElement</c> was embedded in an
    /// anonymous-object graph and passed to <see cref="System.Text.Json.JsonSerializer"/>.
    /// </remarks>
    internal static byte[] BuildEventsJson(List<IEventToPersist> events)
    {
        using var stream = new MemoryStream();
        using var writer = new Utf8JsonWriter(stream);

        writer.WriteStartArray();
        foreach (var e in events)
        {
            writer.WriteStartObject();

            writer.WriteString("event_id", e.Id);
            writer.WriteString("event_type", e.EventType.Id);

            writer.WriteStartArray("event_tags");
            foreach (var tag in e.Tags)
                writer.WriteStringValue(tag.Value);
            writer.WriteEndArray();

            // Write raw JSON — no parse/clone cycle, no pooled buffer rental.
            writer.WritePropertyName("event_data");
            writer.WriteRawValue(e.EventData);

            writer.WriteStartObject("event_metadata");
            foreach (var kvp in e.Metadata)
                writer.WriteString(kvp.Key, kvp.Value);
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.Flush();
        // UTF-8 bytes straight to the jsonb parameter: decoding to a string here only has
        // Npgsql encode it back.
        return stream.ToArray();
    }
}
