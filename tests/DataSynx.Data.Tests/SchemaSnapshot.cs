using System.Text;
using Npgsql;

namespace DataSynx.Data.Tests;

/// <summary>
/// A canonical text description of the public schema (tables, columns, constraints, indexes), read from the
/// catalogue so it doesn't depend on pg_dump's version. Committed as <c>schema-snapshot.txt</c>: every schema change
/// shows up as a reviewable diff.
/// </summary>
internal static class SchemaSnapshot
{
    public static async Task<string> TakeAsync(NpgsqlDataSource ds)
    {
        var sb = new StringBuilder();
        await AppendAsync(ds, sb, """
            SELECT 'table ' || c.relname
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p')
            ORDER BY 1
            """);
        await AppendAsync(ds, sb, """
            SELECT format('column %s.%s %s%s%s', c.relname, a.attname, format_type(a.atttypid, a.atttypmod),
                          CASE WHEN a.attnotnull THEN ' not null' ELSE '' END,
                          COALESCE(' default ' || pg_get_expr(d.adbin, d.adrelid), '') ||
                          CASE WHEN a.attidentity <> '' THEN ' identity ' || a.attidentity::text ELSE '' END)
            FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'p') AND a.attnum > 0 AND NOT a.attisdropped
            ORDER BY c.relname, a.attnum
            """);
        await AppendAsync(ds, sb, """
            SELECT format('constraint %s.%s %s', c.relname, k.conname, pg_get_constraintdef(k.oid, true))
            FROM pg_constraint k JOIN pg_class c ON c.oid = k.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public'
            ORDER BY c.relname, k.conname
            """);
        await AppendAsync(ds, sb, """
            SELECT 'index ' || indexdef FROM pg_indexes WHERE schemaname = 'public' ORDER BY tablename, indexname
            """);
        return sb.ToString();
    }

    private static async Task AppendAsync(NpgsqlDataSource ds, StringBuilder sb, string sql)
    {
        await using var cmd = ds.CreateCommand(sql);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            sb.Append(reader.GetString(0)).Append('\n');
        }
    }
}
