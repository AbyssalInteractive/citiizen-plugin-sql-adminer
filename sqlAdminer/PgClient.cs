using System.Data;
using Npgsql;

namespace Abyssal.SqlAdminer;

/// <summary>Thin Npgsql wrapper exposing the operations the web UI needs.</summary>
internal sealed class PgClient
{
    private readonly string _connectionString;

    public PgClient(string connectionString) => _connectionString = connectionString;

    public async Task<List<TableRef>> ListTablesAsync(CancellationToken ct)
    {
        const string sql = """
            SELECT table_schema, table_name
            FROM information_schema.tables
            WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
              AND table_type = 'BASE TABLE'
            ORDER BY table_schema, table_name
            """;

        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var result = new List<TableRef>();
        while (await reader.ReadAsync(ct))
            result.Add(new TableRef(reader.GetString(0), reader.GetString(1)));
        return result;
    }

    public async Task<TableSchema> GetColumnsAsync(string schema, string table, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);

        var columns = new List<ColumnInfo>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT column_name, data_type, is_nullable
            FROM information_schema.columns
            WHERE table_schema = @s AND table_name = @t
            ORDER BY ordinal_position
            """, conn))
        {
            cmd.Parameters.AddWithValue("@s", schema);
            cmd.Parameters.AddWithValue("@t", table);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                columns.Add(new ColumnInfo(r.GetString(0), r.GetString(1), r.GetString(2) == "YES", IsPk: false));
        }

        var pkNames = new HashSet<string>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT a.attname
            FROM pg_index i
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
            WHERE i.indrelid = (quote_ident(@s) || '.' || quote_ident(@t))::regclass
              AND i.indisprimary
            """, conn))
        {
            cmd.Parameters.AddWithValue("@s", schema);
            cmd.Parameters.AddWithValue("@t", table);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) pkNames.Add(r.GetString(0));
        }

        var withPk = columns.Select(c => c with { IsPk = pkNames.Contains(c.Name) }).ToList();
        return new TableSchema(schema, table, withPk);
    }

    public async Task<RowsPage> GetRowsAsync(string schema, string table, int limit, int offset, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);

        string qualified = $"{QuoteIdent(schema)}.{QuoteIdent(table)}";

        long total;
        await using (var countCmd = new NpgsqlCommand($"SELECT COUNT(*) FROM {qualified}", conn))
            total = (long)(await countCmd.ExecuteScalarAsync(ct))!;

        await using var cmd = new NpgsqlCommand($"SELECT * FROM {qualified} LIMIT @l OFFSET @o", conn);
        cmd.Parameters.AddWithValue("@l", limit);
        cmd.Parameters.AddWithValue("@o", offset);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadResultAsync(reader, total, ct);
    }

    public async Task<RowsPage> ExecuteSqlAsync(string sql, CancellationToken ct)
    {
        await using var conn = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);

        // Open a reader unconditionally — non-SELECT statements return zero rows but still expose RecordsAffected.
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await ReadResultAsync(reader, total: null, ct);
    }

    public async Task<int> InsertAsync(string schema, string table, Dictionary<string, object?> values, CancellationToken ct)
    {
        if (values.Count == 0) return 0;

        await using var conn = await OpenAsync(ct);
        var types = await GetColumnTypesAsync(conn, schema, table, values.Keys, ct);

        var cols = values.Keys.ToList();
        var colList = string.Join(", ", cols.Select(QuoteIdent));
        var paramList = string.Join(", ", cols.Select((c, i) => TypedParam($"@p{i}", c, types)));
        string qualified = $"{QuoteIdent(schema)}.{QuoteIdent(table)}";
        string sql = $"INSERT INTO {qualified} ({colList}) VALUES ({paramList})";

        await using var cmd = new NpgsqlCommand(sql, conn);
        for (int i = 0; i < cols.Count; i++)
            cmd.Parameters.AddWithValue($"@p{i}", values[cols[i]] ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> UpdateAsync(string schema, string table, Dictionary<string, object?> pk, Dictionary<string, object?> set, CancellationToken ct)
    {
        if (pk.Count == 0) throw new InvalidOperationException("UPDATE requires at least one primary-key column.");
        if (set.Count == 0) return 0;

        await using var conn = await OpenAsync(ct);
        var types = await GetColumnTypesAsync(conn, schema, table, pk.Keys.Concat(set.Keys), ct);

        var setCols = set.Keys.ToList();
        var setClause = string.Join(", ", setCols.Select((c, i) => $"{QuoteIdent(c)} = {TypedParam($"@s{i}", c, types)}"));
        var pkCols = pk.Keys.ToList();
        var whereClause = string.Join(" AND ", pkCols.Select((c, i) => $"{QuoteIdent(c)} = {TypedParam($"@k{i}", c, types)}"));
        string qualified = $"{QuoteIdent(schema)}.{QuoteIdent(table)}";
        string sql = $"UPDATE {qualified} SET {setClause} WHERE {whereClause}";

        await using var cmd = new NpgsqlCommand(sql, conn);
        for (int i = 0; i < setCols.Count; i++)
            cmd.Parameters.AddWithValue($"@s{i}", set[setCols[i]] ?? DBNull.Value);
        for (int i = 0; i < pkCols.Count; i++)
            cmd.Parameters.AddWithValue($"@k{i}", pk[pkCols[i]] ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> DeleteAsync(string schema, string table, Dictionary<string, object?> pk, CancellationToken ct)
    {
        if (pk.Count == 0) throw new InvalidOperationException("DELETE requires at least one primary-key column.");

        await using var conn = await OpenAsync(ct);
        var types = await GetColumnTypesAsync(conn, schema, table, pk.Keys, ct);

        var pkCols = pk.Keys.ToList();
        var whereClause = string.Join(" AND ", pkCols.Select((c, i) => $"{QuoteIdent(c)} = {TypedParam($"@k{i}", c, types)}"));
        string qualified = $"{QuoteIdent(schema)}.{QuoteIdent(table)}";
        string sql = $"DELETE FROM {qualified} WHERE {whereClause}";

        await using var cmd = new NpgsqlCommand(sql, conn);
        for (int i = 0; i < pkCols.Count; i++)
            cmd.Parameters.AddWithValue($"@k{i}", pk[pkCols[i]] ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Resolves castable Postgres type names (e.g. "integer", "uuid", "character varying(255)")
    /// for the given columns. JSON round-trips PKs and values as strings, so we wrap parameters
    /// in CAST(@p AS &lt;type&gt;) and let Postgres handle the text-to-target conversion.
    /// </summary>
    private static async Task<Dictionary<string, string>> GetColumnTypesAsync(
        NpgsqlConnection conn, string schema, string table, IEnumerable<string> columns, CancellationToken ct)
    {
        var wanted = new HashSet<string>(columns);
        var result = new Dictionary<string, string>(wanted.Count);
        if (wanted.Count == 0) return result;

        await using var cmd = new NpgsqlCommand("""
            SELECT a.attname, format_type(a.atttypid, a.atttypmod)
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = @s AND c.relname = @t
              AND a.attnum > 0 AND NOT a.attisdropped
            """, conn);
        cmd.Parameters.AddWithValue("@s", schema);
        cmd.Parameters.AddWithValue("@t", table);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var name = r.GetString(0);
            if (wanted.Contains(name)) result[name] = r.GetString(1);
        }
        return result;
    }

    private static string TypedParam(string paramName, string column, Dictionary<string, string> types) =>
        types.TryGetValue(column, out var t) ? $"CAST({paramName} AS {t})" : paramName;

    // ---- Helpers ----

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        return conn;
    }

    private static async Task<RowsPage> ReadResultAsync(NpgsqlDataReader reader, long? total, CancellationToken ct)
    {
        var columns = new string[reader.FieldCount];
        for (int i = 0; i < reader.FieldCount; i++) columns[i] = reader.GetName(i);

        var rows = new List<object?[]>();
        while (await reader.ReadAsync(ct))
        {
            var row = new object?[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }

        return new RowsPage(columns, rows, total ?? rows.Count, reader.RecordsAffected);
    }

    /// <summary>
    /// Quotes a PostgreSQL identifier (schema, table, column). Doubles embedded double-quotes.
    /// Wraps in double-quotes even when not strictly required, so reserved words and mixed-case
    /// identifiers work without further thought.
    /// </summary>
    private static string QuoteIdent(string id) => "\"" + id.Replace("\"", "\"\"") + "\"";
}

internal record TableRef(string Schema, string Name);
internal record ColumnInfo(string Name, string DataType, bool Nullable, bool IsPk);
internal record TableSchema(string Schema, string Table, List<ColumnInfo> Columns);
internal record RowsPage(string[] Columns, List<object?[]> Rows, long Total, int RecordsAffected);
