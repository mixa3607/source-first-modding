using Microsoft.Data.Sqlite;
using Sfm.Common.Services;

namespace Sfm.Tools.Services;

internal static class SqliteIndexHelper
{
    public static void BuildAtomic(
        string outputPath,
        string createTablesSql,
        Action<SqliteConnection, SqliteTransaction> populate)
    {
        FileOps.WriteAtomic(outputPath, tempOutput =>
        {
            using var conn = new SqliteConnection($"Data Source={tempOutput};Pooling=False");
            conn.Open();
            ExecuteNonQuery(conn, """
                PRAGMA journal_mode = OFF;
                PRAGMA synchronous = OFF;
                PRAGMA temp_store = MEMORY;
                """);
            ExecuteNonQuery(conn, createTablesSql);

            using var tx = conn.BeginTransaction();
            populate(conn, tx);
            tx.Commit();
        });
    }

    public static void ExecuteNonQuery(SqliteConnection conn, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static void InsertMeta(
        SqliteConnection conn,
        SqliteTransaction tx,
        IEnumerable<(string Key, string Value)> entries)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta (key, value) VALUES ($key, $val);";
        var pKey = cmd.Parameters.Add("$key", SqliteType.Text);
        var pVal = cmd.Parameters.Add("$val", SqliteType.Text);
        cmd.Prepare();

        foreach (var (key, value) in entries)
        {
            pKey.Value = key;
            pVal.Value = value;
            cmd.ExecuteNonQuery();
        }
    }
}
