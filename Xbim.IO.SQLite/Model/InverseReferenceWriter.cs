using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;

namespace Xbim.IO.SQLite
{
    internal sealed class InverseReferenceWriter : IDisposable
    {
        private readonly SqliteCommand _delete;
        private readonly SqliteCommand _insert;

        internal InverseReferenceWriter(SqliteConnection connection, SqliteTransaction transaction)
        {
            _delete = connection.CreateCommand();
            _delete.Transaction = transaction;
            _delete.CommandText = "DELETE FROM inverse_references WHERE from_node = @source";
            _delete.Parameters.Add("@source", SqliteType.Integer);
            _insert = connection.CreateCommand();
            _insert.Transaction = transaction;
            _insert.CommandText = "INSERT OR IGNORE INTO inverse_references(to_node, from_node) VALUES (@target, @source)";
            _insert.Parameters.Add("@target", SqliteType.Integer);
            _insert.Parameters.Add("@source", SqliteType.Integer);
        }

        internal void RemoveSource(int source)
        {
            _delete.Parameters["@source"].Value = source;
            _delete.ExecuteNonQuery();
        }

        internal void ReplaceSource(int source, IEnumerable<int> targets)
        {
            RemoveSource(source);
            _insert.Parameters["@source"].Value = source;
            foreach (var target in targets)
            {
                _insert.Parameters["@target"].Value = target;
                _insert.ExecuteNonQuery();
            }
        }

        public void Dispose()
        {
            _delete.Dispose();
            _insert.Dispose();
        }
    }
}
