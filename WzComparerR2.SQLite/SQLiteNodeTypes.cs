using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace WzComparerR2.SQLite
{
    internal static class SQLiteNodeTypes
    {
        public const string TableName = "__wz_types";

        // Persistent database identifiers. Append new codes; never renumber or reuse one.
        private static readonly Dictionary<string, int> Codes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            { "Int32", 0 },
            { "Directory", 1 },
            { "String", 2 },
            { "Wz_Vector", 3 },
            { "Wz_Uol", 4 },
            { "Wz_Png", 5 },
            { "Null", 6 },
            { "Wz_Image", 7 },
            { "Wz_Convex", 8 },
            { "Int16", 9 },
            { "Single", 10 },
            { "Wz_Sound", 11 },
            { "Double", 12 },
            { "Wz_RawData", 13 },
            { "Wz_Video", 14 },
            { "Wz_File", 15 },
            { "Wz_Directory", 16 },
            { "Boolean", 17 },
            { "Byte", 18 },
            { "SByte", 19 },
            { "UInt16", 20 },
            { "UInt32", 21 },
            { "Int64", 22 },
            { "UInt64", 23 },
            { "Decimal", 24 },
            { "Byte[]", 25 },
            { "Ms_File", 26 },
            { "Ms_FileV2", 27 },
            { "Ms_Image", 28 },
            { "Ms_ImageV2", 29 },
            { "Wz_PngMulti", 30 }
        };

        public static int GetCode(string name) => Codes.TryGetValue(name, out int code)
            ? code : throw new InvalidDataException($"未定义 SQLite 节点类型：{name}");

        public static void EnsureTable(SqliteCommand command)
        {
            command.CommandText = $"SELECT 1 FROM sqlite_master WHERE name = '{TableName}' COLLATE NOCASE AND type = 'table'";
            if (command.ExecuteScalar() == null)
            {
                command.CommandText = $"CREATE TABLE {TableName} (code INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE)";
                command.ExecuteNonQuery();
                command.CommandText = $"INSERT INTO {TableName} (code, name) VALUES ($code, $name)";
                var code = command.Parameters.Add("$code", SqliteType.Integer);
                var name = command.Parameters.Add("$name", SqliteType.Text);
                foreach (var entry in Codes)
                {
                    code.Value = entry.Value;
                    name.Value = entry.Key;
                    command.ExecuteNonQuery();
                }
                command.Parameters.Clear();
                return;
            }

            // Never silently reinterpret existing data with a different dictionary.
            command.CommandText = $"SELECT * FROM {TableName}";
            using var reader = command.ExecuteReader();
            if (reader.FieldCount != 2 || reader.GetName(0) != "code" || reader.GetName(1) != "name"
                || reader.GetDataTypeName(0) != "INTEGER" || reader.GetDataTypeName(1) != "TEXT")
                throw new InvalidDataException($"类型配置表 {TableName} 的结构不兼容。");

            var remaining = new Dictionary<string, int>(Codes, StringComparer.Ordinal);
            while (reader.Read())
            {
                if (!(reader[0] is long code) || !(reader[1] is string name)
                    || !remaining.TryGetValue(name, out int expected) || expected != code)
                    throw new InvalidDataException($"类型配置表 {TableName} 与程序定义不一致。");
                remaining.Remove(name);
            }
            if (remaining.Count != 0)
                throw new InvalidDataException($"类型配置表 {TableName} 缺少节点类型。");
        }
    }
}