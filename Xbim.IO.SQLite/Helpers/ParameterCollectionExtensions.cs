using Microsoft.Data.Sqlite;
using System.Data.Common;

namespace Xbim.IO.SQLite
{
    public static class ParameterCollectionExtensions
    {
        public static void SetWithValue(this SqliteParameterCollection paramColl, string paramName, object paramValue )
        {
            if (paramColl.Contains(paramName))
                paramColl[paramName].Value = paramValue;
            else
                paramColl.AddWithValue(paramName, paramValue);
        }
        public static void SetWithValue(this DbParameterCollection paramColl, string paramName, object paramValue)
        {
            if (paramColl.Contains(paramName))
                paramColl[paramName].Value = paramValue;
            else
                paramColl.Add(new SqliteParameter( paramName, paramValue));
        }
    }
}
