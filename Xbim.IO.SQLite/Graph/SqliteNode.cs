using System;
using System.Collections.Generic;
using System.Text;

namespace Xbim.IO.SQLite
{
    public class SqliteNode
    {
        public int Id { get; set; }
        public short Type { get; set; }
        public byte[] Data { get; set; }

        public bool HasData => Data.Length > 0;
        private HashSet<int> _arcs = new HashSet<int>();
        public ISet<int> Arcs => _arcs;
        public override string ToString()
        {
            return $"{Id}, {Type}, {Data}";
        }

        /// <summary>
        /// Helper method for UI Data is fundamentally in bytes
        /// </summary>
        public string DataString { get => Encoding.ASCII.GetString(Data); set => Data = Encoding.ASCII.GetBytes(value); }
    }

    public class SqliteNodeIdComparer : IEqualityComparer<SqliteNode>
    {
        public bool Equals(SqliteNode x, SqliteNode y)
        {
            return x.Id == y.Id;
        }

        public int GetHashCode(SqliteNode gn)
        {
            return gn.Id;
        }
    }
}
