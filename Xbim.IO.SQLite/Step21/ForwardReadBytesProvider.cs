using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Xbim.IO.SQLite.Step21
{
    /// <summary>
    /// Reads forward from the stream's current position in 4 MB chunks. Resetting is not supported.
    /// </summary>
    internal class ForwardReadBytesProvider : IBytesProvider
    {
        const int Mb = 1024 * 1024;
        const int FourMb = 4 * Mb;
        private byte[] _blueBuffer = new byte[FourMb];
        private byte[] _greenBuffer = new byte[FourMb];
        private byte[] _activeBuffer = null;
        private Stream _inputStream;
        private int _bufferLength;
        private int _bufferOffset;
        private Task<int> _bufferReadTask;
        private MemoryStream _cache;
        private bool _caching;
        private byte[] _newLine;
        private byte _current;
        public long Position { get; private set; }

        public ForwardReadBytesProvider(Stream inputStrm, bool withCache = false)
        {
            _inputStream = inputStrm;
            if (withCache) _cache = new MemoryStream(4096);
            _newLine = Encoding.ASCII.GetBytes(Environment.NewLine);

            _bufferLength = FourMb;
            PageRead();
        }
        public void BeginCache()
        {
            _cache.Seek(0, SeekOrigin.Begin);
            _cache.SetLength(0);
            _caching = true;
            if (_current != 0) _cache.WriteByte(_current);
        }
        public void BeginCache(string label)
        {
            _cache.Seek(0, SeekOrigin.Begin);
            _cache.SetLength(0);
            _caching = true;
            var labelBytes = Encoding.ASCII.GetBytes(label);
            _cache.Write(labelBytes, 0, labelBytes.Length);
            if (_current != 0) _cache.WriteByte(_current);
        }
        public byte[] EndCache()
        {
            _caching = false;
            return _cache.ToArray();
        }
        public byte[] Cached => _cache.ToArray();

        public bool Caching { get => _caching; }

        private int Cache(int b)
        {

            _current = (byte)b;
            if (_caching)
                _cache.WriteByte(_current);
            return _current;
        }
        public int ReadByte()
        {
            if (_bufferLength <= 0)
                return -1; //we are done eof

            if (_bufferOffset <= (_bufferLength - 1))
            {
                var b = _activeBuffer[_bufferOffset];
                Position++;
                _bufferOffset++;
                return Cache(b);
            }
            else //we have reached the end of the buffer, load a new one
            {
                if (PageRead()) return ReadByte();
                else
                    return -1;
            }
        }

        /// <summary>Resetting a forward-only provider is not supported.</summary>
        /// <exception cref="NotSupportedException">Always thrown because this provider is forward-only.</exception>
        public void Reset()
        {
            throw new NotSupportedException("The forward-only byte provider cannot be reset.");
        }

        private bool PageRead()
        {
            if (_bufferLength != FourMb) return false; //we have processed the last full page already
            if (_activeBuffer == null)
            {
                _activeBuffer = _blueBuffer;
                _bufferLength = Read(_activeBuffer);

                if (_bufferLength == FourMb) //there is more to come
                    _bufferReadTask = Task.Run(() => Read(_greenBuffer));
            }
            else if (_activeBuffer == _blueBuffer)
            {
                //wait for the green buffer
                Task.WaitAll(_bufferReadTask);
                _bufferLength = _bufferReadTask.Result;
                _activeBuffer = _greenBuffer;

                if (_bufferLength == FourMb) //there is more to come
                    _bufferReadTask = Task.Run(() => Read(_blueBuffer));
            }
            else if (_activeBuffer == _greenBuffer)
            {
                //wait for the green buffer
                Task.WaitAll(_bufferReadTask);
                _bufferLength = _bufferReadTask.Result;
                _activeBuffer = _blueBuffer;
                if (_bufferLength == FourMb) //there is more to come
                    _bufferReadTask = Task.Run(() => Read(_greenBuffer));

            }

            if (_bufferLength > FourMb) throw new Exception("Incorrect number of bytes read");

            if (_bufferLength > 0) // we have a full or partial payload
            {
                _bufferOffset = 0;
                return true;
            }
            else
            {

                return false;
            }
        }


        /// <summary>
        /// Reads the input stream into the specified buffer.
        /// Handles partial reads of DeflateStream and GZipStream
        /// </summary>
        /// <param name="buffer">The buffer.</param>
        /// <returns>Number of bytes read.</returns>
        private int Read(byte[] buffer)
        {
            int totalRead = 0;
            while (totalRead < FourMb)
            {
                int bytesRead = _inputStream.Read(buffer, totalRead, FourMb - totalRead);
                if (bytesRead == 0) break;
                totalRead += bytesRead;
            }
            return totalRead;
        }
    }
}
