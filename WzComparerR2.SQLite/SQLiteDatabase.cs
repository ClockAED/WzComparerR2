using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;
using WzComparerR2.WzLib;

namespace WzComparerR2.SQLite
{
    public sealed class ExportResult
    {
        public long Written { get; internal set; }
        public long Skipped { get; internal set; }
        public string LogPath { get; internal set; }
    }

    public static class SQLiteDatabase
    {
        private static SqliteConnection CreateConnection(string path)
        {
            return new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath(path),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString());
        }

        public static void Create(string path)
        {
            path = Path.GetFullPath(path);
            string tempPath = Path.Combine(Path.GetDirectoryName(path), Path.GetRandomFileName());
            File.Open(tempPath, FileMode.CreateNew, FileAccess.Write).Dispose();
            try
            {
                using (var connection = CreateConnection(tempPath))
                {
                    connection.Open();
                    using var transaction = connection.BeginTransaction();
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    SQLiteNodeTypes.EnsureTable(command);
                    transaction.Commit();
                }
                // Only publish a complete database, and never replace an existing file.
                File.Move(tempPath, path);
            }
            catch
            {
                File.Delete(tempPath);
                throw;
            }
        }

        public static void Vacuum(string path)
        {
            using var connection = CreateConnection(path);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "VACUUM";
            command.ExecuteNonQuery();
        }

        public static void Validate(string path)
        {
            using var connection = CreateConnection(path);
            connection.Open();
            using var command = connection.CreateCommand();
            // Opening alone does not force SQLite to read the file header.
            command.CommandText = "SELECT count(*) FROM sqlite_master";
            command.ExecuteScalar();
        }

        public static ExportResult Export(string path, Wz_Node root, CancellationToken cancellationToken = default,
            Action<long> progress = null, bool exportCanvas = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = WzNodeExporter.GetTableName(root);
            ValidateTableName(name);
            bool splitRoot = WzNodeExporter.IsSplitRoot(root);

            using var connection = CreateConnection(path);
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // Keep more B-tree pages in memory during out-of-order path inserts (64 MiB).
            command.CommandText = "PRAGMA cache_size = -65536";
            command.ExecuteNonQuery();
            SQLiteNodeTypes.EnsureTable(command);

            var writers = new Dictionary<string, TableWriter>(StringComparer.Ordinal);
            var result = new ExportResult();
            var timer = Stopwatch.StartNew();
            StreamWriter log = null;

            TableWriter GetWriter(string tableName)
            {
                if (!writers.TryGetValue(tableName, out TableWriter writer))
                {
                    ValidateTableName(tableName);
                    writer = new TableWriter(connection, transaction, tableName);
                    writers.Add(tableName, writer);
                }
                return writer;
            }

            try
            {
                if (!splitRoot)
                {
                    writers.Add(name, new TableWriter(connection, transaction, name));
                }
                WzNodeExporter.Traverse(root, (tableName, nodePath, nodeType, data) =>
                {
                    TableWriter writer = GetWriter(tableName);
                    writer.Id.Value = nodePath;
                    writer.Type.Value = SQLiteNodeTypes.GetCode(nodeType);
                    writer.Value.Value = data;
                    if (writer.Execute() == 0)
                    {
                        if (log == null)
                        {
                            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WzComparerR2", "Logs");
                            Directory.CreateDirectory(folder);
                            result.LogPath = Path.Combine(folder, $"SQLite-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
                            log = new StreamWriter(result.LogPath);
                            log.WriteLine($"SQLite: {path}\t表: {name}");
                        }
                        string tablePrefix = tableName == name ? string.Empty : $"[{tableName}] ";
                        log.WriteLine($"{DateTime.Now:O}\t跳过重复 id: {tablePrefix}{nodePath}");
                        result.Skipped++;
                    }
                    else
                    {
                        result.Written++;
                    }
                    if (timer.ElapsedMilliseconds >= 150)
                    {
                        progress?.Invoke(result.Written + result.Skipped);
                        timer.Restart();
                    }
                }, cancellationToken, exportCanvas, ensureTable => GetWriter(ensureTable));
            }
            finally
            {
                foreach (TableWriter writer in writers.Values)
                {
                    writer.Dispose();
                }
                log?.Dispose();
            }
            progress?.Invoke(result.Written + result.Skipped);
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return result;
        }

        private static void ValidateTableName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf('\0') >= 0 || name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
                || name.Equals(SQLiteNodeTypes.TableName, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"节点名称不能用作 SQLite 表名：{name}");
        }

        private static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

        private sealed class TableWriter : IDisposable
        {
            private readonly SqliteCommand command;

            public TableWriter(SqliteConnection connection, SqliteTransaction transaction, string tableName)
            {
                string table = QuoteIdentifier(tableName);
                using (var ensure = connection.CreateCommand())
                {
                    ensure.Transaction = transaction;
                    EnsureTable(ensure, table);
                }
                command = connection.CreateCommand();
                try
                {
                    command.Transaction = transaction;
                    command.CommandText = $"INSERT INTO {table} (id, type, value) VALUES ($id, $type, $value) ON CONFLICT(id) DO NOTHING";
                    Id = command.Parameters.Add("$id", SqliteType.Text);
                    Type = command.Parameters.Add("$type", SqliteType.Integer);
                    Value = command.Parameters.AddWithValue("$value", DBNull.Value);
                    command.Prepare();
                }
                catch
                {
                    command.Dispose();
                    throw;
                }
            }

            public SqliteParameter Id { get; }
            public SqliteParameter Type { get; }
            public SqliteParameter Value { get; }

            public int Execute() => command.ExecuteNonQuery();

            public void Dispose() => command.Dispose();
        }

        private static void EnsureTable(SqliteCommand command, string table)
        {
            // Store each path only once, without a separate rowid-to-path index.
            // BLOB affinity preserves numbers, text and bytes without coercion.
            command.CommandText = $"CREATE TABLE IF NOT EXISTS {table} (id TEXT PRIMARY KEY, type INTEGER NOT NULL, value BLOB) WITHOUT ROWID";
            command.ExecuteNonQuery();
            command.CommandText = $"PRAGMA table_xinfo({table})";
            using var reader = command.ExecuteReader();
            bool Column(string name, string type) => reader.Read()
                && string.Equals(reader.GetString(1), name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(reader.GetString(2), type, StringComparison.OrdinalIgnoreCase)
                && reader.GetInt32(6) == 0;

            // Preparing the targeted ON CONFLICT clause also checks for a unique id key.
            if (!Column("id", "TEXT") || !Column("type", "INTEGER") || !Column("value", "BLOB") || reader.Read())
                throw new InvalidDataException($"已有表 {table} 的结构不兼容，需要 id TEXT PRIMARY KEY、type INTEGER、value BLOB。");
        }
    }
}