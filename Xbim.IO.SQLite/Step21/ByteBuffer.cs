namespace Xbim.IO.SQLite
{
    /// <summary>
    /// This class reads bytes from a byte array as required
    /// </summary>
    internal sealed class ByteBuffer : ScanBuff
    {
        private byte[] _data;        // input buffer
        private int _position;          // current position in buffer
        private int _length;

        public ByteBuffer(byte[] source)
        {
            _data = source;
            _length = source.Length;
            FileName = null;
        }

        public void Init(int length)
        {
            _length = length;
            _position = 0;
        }

        public override int Read()
        {
            if (_position < _length) return _data[_position++];
            else if (_position == _length) { _position++; return '0'; }   // one strike, see EOF
            else { _position++; return EndOfFile; }                // two strikes and you're out!
        }

        public override string GetString(int begin, int limit)
        {
            //  "limit" can be greater than sLen with the BABEL
            //  option set.  Read returns a "virtual" EOL if
            //  an attempt is made to read past the end of the
            //  string buffer.  Without the guard any attempt 
            //  to fetch yytext for a token that includes the 
            //  EOL will throw an index exception.
            if (limit > _length) limit = _length;
            if (limit <= begin) return "";
            else return System.Text.Encoding.ASCII.GetString(_data, begin, limit - begin);
        }

        public int GetLabel(int begin, int limit)
        {
            //  "limit" can be greater than sLen with the BABEL
            //  option set.  Read returns a "virtual" EOL if
            //  an attempt is made to read past the end of the
            //  string buffer.  Without the guard any attempt 
            //  to fetch yytext for a token that includes the 
            //  EOL will throw an index exception.
            if (limit > _length) limit = _length;
            if (limit <= begin) return -1;
            int label = 0;
            for (int i = begin + 1; i < limit; i++)
            {
                var c = _data[i] - '0';
                if (c > -1 && c < 10) //makes sure we don't add any # or other characters in
                    label = label * 10 + c;
            }
            return label;
        }

        public override int Pos
        {
            get { return _position; }
            set { _position = value; }
        }

        public override string ToString() { return "ByteBuffer"; }
    }
}
