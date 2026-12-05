using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Xbim.IO
{
    public enum XbimStoreType
    {
        EsentDatabase,
        InMemoryModel,
        /// <summary>A SQLite-backed model.</summary>
        SqliteDatabase
    }
}
