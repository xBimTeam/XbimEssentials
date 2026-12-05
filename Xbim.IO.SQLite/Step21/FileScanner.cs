using System.IO;
using System.Runtime.CompilerServices;
using Xbim.Common.Exceptions;

namespace Xbim.IO.SQLite.Step21
{
    /// <summary>
    /// This is low level manually implemented highly optimized forward-only byte scanner for STEP21 files.
    /// It operates on stream representing ASCII file. 
    /// </summary>
    public class FileScanner
    {
        internal IBytesProvider Data { get; private set; }

        /// <summary>
        /// Constructs new scanner operating on a stream
        /// </summary>
        /// <param name="stream"></param>
        public FileScanner(Stream stream)
        {
            Data = new StreamBytesProvider(stream);
            MatchIdentities = true;
        }

        /// <summary>
        /// Constructs new scanner operating on a byte array
        /// </summary>
        /// <param name="data"></param>
        /// <param name="length"></param>
        public FileScanner(byte[] data, int length)
        {
            Data = new ArrayBytesProvider(data, length);
            MatchIdentities = true;
        }

        public FileScanner(IBytesProvider provider)
        {
            Data = provider;
            MatchIdentities = true;
        }

        /// <summary>
        /// Current position in the stream
        /// </summary>
        public long Position { get; private set; }
        public byte EntityDataOffset { get; private set; }

        /// <summary>
        /// Current label (only relevant when the token is Entity or Identity)
        /// </summary>
        public int Label { get; private set; }

        /// <summary>
        /// Current type (only relevant when the token is Entity)
        /// </summary>
        public string Type { get; private set; }

        /// <summary>
        /// File schema if detected
        /// </summary>
        public string Schema { get; private set; }

        /// <summary>
        /// Order of the current property (only relevant when the token is Identity)
        /// </summary>
        public int PropertyOrder { get; private set; }

        //circular buffer of small size used to keep the end of actual string to validate ending of the string
        private readonly CircularStringCache _strCache = new CircularStringCache(8);

        //char buffer for names of types
        private readonly char[] _charBuffer = new char[128];

        //buffer of int values to build integer values of labels
        private readonly int[] _intBuffer = new int[32];

        //counter of depth of brackets '(' ')'. This is used to identify end of entity.
        private int _bracketDepth;

        /// <summary>
        /// This setting can be used at any time to stop matching the identities in the file. Default value is 'true'
        /// </summary>
        public bool MatchIdentities { get; set; } = true;

        //it is necessary to post increment property index at the beginning to establish the right scope
        private bool _postIncrementPropertyOrder;

        /// <summary>
        /// Use this to reset scanning to the beginning of the source. Useful if scanner is being reused over time
        /// with byte array source of data to avoid too many class instantiations.
        /// </summary>
        internal void Reset(IBytesProvider provider = null)
        {
            if (provider == null)
            {
                Data.Reset();
            }
            else
            {
                Data = provider;
            }

            Position = 0;
            EntityDataOffset = 0;
            Label = 0;
            Type = null;
            PropertyOrder = 0;
            _bracketDepth = 0;
            _postIncrementPropertyOrder = false;
        }

        /// <summary>
        /// Reads the input file until new token is found and returned.
        /// For some tokens other relevant values are set in the fields of this object. 
        /// It is Label, Type and Position for Entity, Position for EndEntity and Label for Identity.
        /// EOF is returned when the end of file is reached.
        /// </summary>
        /// <returns>Next token in the input</returns>
        public Token Next()
        {
            if (_postIncrementPropertyOrder)
            {
                PropertyOrder++;
                _postIncrementPropertyOrder = false;
            }

            int c;
            do
            {
                c = Data.ReadByte();
                if (c == -1)
                    return Token.EOF;

                c = FirstNonWhiteSpace(c); //skip all white spaces

                if (c == 47)// '/' means it might be beginning of the comment
                {
                    c = Data.ReadByte();
                    if (c == 42) // '*' means this is a start of comment so consume everything up to '*/'
                    {
                        var lastWasStar = false;
                        do
                        {
                            c = Data.ReadByte();
                            if (c == 42)
                            {
                                lastWasStar = true;
                                continue;
                            }

                            if (c == 47 && lastWasStar)
                                break; //stop eating the stream at the end of comment

                            lastWasStar = false;
                        } while (c != -1);
                    }
                }

                if (c == 39) // ' means this is a start of the string. All string should be consumed now to prevent catching inner data
                {
                    var length = 0;

                    do
                    {
                        c = Data.ReadByte();
                        if (c == -1)
                            return Token.EOF;

                        if (c == 39) // ' might be a matching end of the string if it is not a part of some escape sequence
                        {
                            if (length > 2 && //ISO 8859-1 encoding \S\' -> §
                                _strCache[length - 3] == 92 && // '\'
                                _strCache[length - 2] == 83 && // 'S'
                                _strCache[length - 1] == 92)  // '\'
                            {
                                _strCache[length++] = (byte)c;
                                continue;
                            }

                            //read next character in case it is escaped quote
                            c = Data.ReadByte();
                            if (c == 39) //escaped as double quote mark ''
                            {
                                _strCache[length++] = (byte)c;
                                continue;
                            }
                            break;
                        }

                        //save to buffer for future checks
                        _strCache[length++] = (byte)c;

                    } while (c != -1);
                }
                if (c == 35) // '#' is a start of entity or identity
                {
                    var length = 0;
                    Position = Data.Position - 1;
                    do
                    {
                        c = Data.ReadByte();
                        if (IsDigit(c)) //digits are <48,57> inclusively
                        {
                            _intBuffer[length++] = c; //buffer data for future use as a number
                            continue;
                        }

                        if (length == 0)
                            break;

                        c = FirstNonWhiteSpace(c); //skip white spaces

                        if (IsEquals(c))
                        {
                            //get type name
                            c = Data.ReadByte();
                            c = FirstNonWhiteSpace(c);
                            if (!IsIdentifier(c))
                                throw new XbimParserException("Wrong format of the input data.");

                            //convert data to integer
                            Label = GetInt(length);

                            //start collecting new data
                            length = 0;
                            while (IsIdentifier(c))
                            {
                                _charBuffer[length++] = (char)c; //buffer data for future use as a type name (! this is 18% of the CPU time!)
                                c = Data.ReadByte();
                            }
                            Type = GetString(length);

                            c = FirstNonWhiteSpace(c);
                            if (c != 40) // opening '('
                                throw new XbimParserException("Wrong format of the input data.");

                            _bracketDepth = 1;
                            PropertyOrder = 1; //order is 1 based
                            EntityDataOffset = (byte)(Data.Position - Position - 1);
                            return Token.Entity;
                        }

                        if (MatchIdentities)
                        {
                            if (c == 41) // count closing ')' if it is the one character
                                _bracketDepth--;

                            if (c == 44 && _bracketDepth == 1)
                                // count property index if separation ',' is found and nesting is on 1 level
                                //we can't increment PropertyIndex now because it is in scope of the next value
                                //so we only set the flag and increment in the next call to Next().
                                _postIncrementPropertyOrder = true;

                            //convert data to integer
                            Label = GetInt(length);
                            return Token.Identity;
                        }
                        break;
                    } while (c != -1);
                }

                if (c == 'F') // might be a FILE_SCHEMA
                {
                    var match = true;
                    for (int i = 1; i < schema.Length; i++)
                    {
                        c = Data.ReadByte();
                        if (c != schema[i])
                        {
                            match = false;
                            break;
                        }
                    }

                    if (!match) {
                        continue;
                    }

                    // read to first string
                    do { c = Data.ReadByte(); } while (c != '\'');

                    //start collecting new data until next "'"
                    var length = 0;
                    while ((c = Data.ReadByte()) != '\'')
                    {
                        _charBuffer[length++] = (char)c; // buffer data for future use as a number
                    }
                    Schema = GetString(length);

                    return Token.Schema;
                }

                //E might be a start of ENDSEC; == {69, 78, 68, 83, 69, 67 59}
                //                                  E   N   D   S   E   C  ;
                // or it might be END-ISO-10303-21 == { 69, 78, 68, 45, 73, 83, 79, 45, 49, 48, 51, 48, 51, 45 ,50 ,49, 59 }
                //                                      E   N   D   -   I   S   O   -   1   0   3   0   3   -   2   1   ;
                if (c == 69) //E
                {
                    c = Data.ReadByte();
                    if (c == 78) //N
                    {
                        c = Data.ReadByte();
                        if (c == 68) //D
                        {
                            c = Data.ReadByte();
                            if (c == 83) //it might be ENDSEC;
                            {
                                for (int i = 4; i < endsec.Length; i++)
                                {
                                    c = Data.ReadByte();
                                    if (c != endsec[i])
                                        break;
                                    if (c == 59) // ';'
                                        return Token.EndSection;
                                }
                            }
                            else if (c == 45) //it might be END-ISO-10303-21
                            {
                                for (int i = 4; i < endiso.Length; i++)
                                {
                                    c = Data.ReadByte();
                                    if (c != endiso[i])
                                        break;
                                    if (c == 59) // ';'
                                        return Token.EndIso;
                                }
                            }
                        }
                    }
                }

                if (c == 40) // opening '('
                    _bracketDepth++;

                if (c == 41) // closing ')'
                    _bracketDepth--;

                if (c == 44 && _bracketDepth == 1) // count property index if separation ',' is found and nesting is on 1 level
                    PropertyOrder++;

                if (c == 59 && _bracketDepth == 0) // ';' is end of entity if depth of brackets is 0
                {
                    Position = Data.Position;
                    return Token.EndEntity;
                }
            } while (c != -1);

            return Token.EOF;
        }

        private static readonly byte[] schema = new byte[] { (byte)'F', (byte)'I', (byte)'L', (byte)'E', (byte)'_', (byte)'S', (byte)'C', (byte)'H', (byte)'E', (byte)'M', (byte)'A' };

        private static readonly byte[] endsec = new byte[] { 69, 78, 68, 83, 69, 67, 59 }; //ENDSEC;
        private static readonly byte[] endiso = new byte[] { 69, 78, 68, 45, 73, 83, 79, 45, 49, 48, 51, 48, 51, 45, 50, 49, 59 }; //END-ISO-10303-21;

        private int FirstNonWhiteSpace(int current)
        {
            while (IsWhiteSpace(current))
            {
                current = Data.ReadByte();
            }
            return current;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsDigit(int code)
        {
            return 47 < code && code < 58;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsWhiteSpace(int code)
        {
            return code == 32 || code == 9 || code == 10 || code == 13; // space, tab, LF, CR
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsEquals(int code)
        {
            return code == 61;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsIdentifier(int c)
        {
            return IsLetter(c) || IsDigit(c) || c == 95; // 95 = '_'
        }

        private static bool IsLetter(int c)
        {
            return (c > 64 && c < 91) || (c > 96 && c < 123); // A-Z, a-z
        }

        private int GetInt(int length)
        {
            var result = 0;
            for (var i = 0; i < length; i++)
            {
                var segment = _intBuffer[i] - 48; // 48 is '0' in ASCII
                result = result * 10 + segment;
            }
            return result;
        }

        public string GetString(int length)
        {
            return new string(_charBuffer, 0, length);
        }
    }

    public enum Token
    {
        Empty,
        Entity,
        EndEntity,
        Identity,
        EndSection,
        EndIso,
        Schema,
        EOF
    }

    internal class CircularStringCache
    {
        private readonly int _capacity;
        private readonly byte[] _data;

        public CircularStringCache(int capacity)
        {
            _capacity = capacity;
            _data = new byte[capacity];
        }

        public byte this[int index]
        {
            get { return _data[index % _capacity]; }
            set { _data[index % _capacity] = value; }
        }
    }
}