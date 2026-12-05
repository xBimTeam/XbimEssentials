using System.IO;
using Xbim.Common.Exceptions;

namespace Xbim.IO.SQLite.Step21
{
    public interface IBytesProvider
    {
        int ReadByte();
        long Position { get; }
        void Reset();
    }

    internal class StreamBytesProvider : IBytesProvider
    {
        private readonly byte[] _buffer = new byte[0xFFFFF];
        private readonly Stream _stream;
        private long _position = 0;
        private int _bufferPosition = 0;
        private int _bufferLength = 0;

        public StreamBytesProvider(Stream stream)
        {
            _stream = stream;
        }

        public long Position => _position;

        public int ReadByte()
        {
            if (_bufferPosition < _bufferLength)
            {
                _position++;
                return _buffer[_bufferPosition++];
            }

            _bufferPosition = 0;
            _bufferLength = _stream.Read(_buffer, 0, _buffer.Length);
            if (_bufferLength == 0)
                return -1;

            _position++;
            return _buffer[_bufferPosition++];
        }

        public void Reset()
        {
            if (_stream.CanSeek)
            {
                _stream.Seek(0, SeekOrigin.Begin);
                _position = 0;
                _bufferPosition = 0;
            }
            else
            {
                throw new XbimParserException("Stream bytes provider is not seekable.");
            }
        }
    }

    internal class ArrayBytesProvider : IBytesProvider
    {
        public byte[] Bytes;
        public int Length;

        public ArrayBytesProvider(byte[] data, int length)
        {
            Bytes = data;
            Length = length;
        }

        public long Position { get; private set; } = 0;

        public int ReadByte()
        {
            if (Position == Bytes.Length || Position == Length)
                return -1;

            return Bytes[Position++];
        }

        public void Reset()
        {
            Position = 0;
        }
    }
}
