using Microsoft.Data.Sqlite;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Xbim.IO.SQLite
{
    internal static class SqliteDatabaseStream
    {
        private const int DeserializeFreeOnClose = 1;
        private const int DeserializeReadOnlyFlag = 4;
        private const int BufferSize = 81920;

        internal static async Task<byte[]> ReadImageAsync(Stream stream)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (!stream.CanRead)
                throw new ArgumentException("The database stream must be readable.", nameof(stream));

            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory).ConfigureAwait(false);
            if (memory.Length == 0)
                throw new InvalidDataException("The database stream is empty.");
            if (memory.Length > int.MaxValue)
                throw new NotSupportedException("SQLite database streams larger than 2 GB are not supported.");

            return memory.ToArray();
        }

        internal static void DeserializeReadOnly(SqliteConnection connection, byte[] image)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (image == null)
                throw new ArgumentNullException(nameof(image));

            var buffer = SQLitePCL.raw.sqlite3_malloc64(image.LongLength);
            if (buffer == IntPtr.Zero)
                throw new OutOfMemoryException("SQLite could not allocate memory for the database stream.");

            var bufferOwnedBySqlite = false;
            try
            {
                Marshal.Copy(image, 0, buffer, image.Length);
                var result = SQLitePCL.raw.sqlite3_deserialize(
                    connection.Handle,
                    "main",
                    buffer,
                    image.LongLength,
                    image.LongLength,
                    DeserializeFreeOnClose | DeserializeReadOnlyFlag);
                if (result != 0)
                    throw new InvalidDataException($"SQLite could not deserialize the database stream (result code {result}).");

                bufferOwnedBySqlite = true;
            }
            finally
            {
                if (!bufferOwnedBySqlite)
                    SQLitePCL.raw.sqlite3_free(buffer);
            }
        }

        internal static void Serialize(SqliteConnection connection, Stream stream)
        {
            if (connection == null)
                throw new ArgumentNullException(nameof(connection));
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (!stream.CanWrite)
                throw new ArgumentException("The database stream must be writable.", nameof(stream));

            var buffer = SQLitePCL.raw.sqlite3_serialize(connection.Handle, "main", out var length, 0);
            if (buffer == IntPtr.Zero)
                throw new InvalidOperationException("SQLite could not serialize the database.");

            try
            {
                var chunk = new byte[BufferSize];
                long offset = 0;
                while (offset < length)
                {
                    var count = (int)Math.Min(chunk.Length, length - offset);
                    var source = new IntPtr(buffer.ToInt64() + offset);
                    Marshal.Copy(source, chunk, 0, count);
                    stream.Write(chunk, 0, count);
                    offset += count;
                }
            }
            finally
            {
                SQLitePCL.raw.sqlite3_free(buffer);
            }
        }
    }
}
