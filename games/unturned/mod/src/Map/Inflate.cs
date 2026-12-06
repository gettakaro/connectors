using System;
using System.IO;

namespace TakaroUnturned.Map
{
    /// <summary>
    /// A small managed DEFLATE (RFC 1951) decoder. The game's Mono may lack the native zlib that
    /// System.IO.Compression.DeflateStream needs on Linux, and the map image is read once off the game thread,
    /// so a plain decoder is the dependable choice.
    /// </summary>
    public static class Inflate
    {
        static readonly int[] LenBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        static readonly int[] LenExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        static readonly int[] DistBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
        static readonly int[] DistExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };
        static readonly int[] CodeLenOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

        sealed class Huffman
        {
            public readonly short[] Counts = new short[16];
            public readonly short[] Symbols;
            public Huffman(int n) { Symbols = new short[n]; }

            public static Huffman Build(byte[] lengths, int offset, int n)
            {
                var h = new Huffman(n);
                for (int i = 0; i < n; i++) h.Counts[lengths[offset + i]]++;
                h.Counts[0] = 0;
                var offs = new short[16];
                for (int i = 1; i < 16; i++) offs[i] = (short)(offs[i - 1] + h.Counts[i - 1]);
                for (int i = 0; i < n; i++) if (lengths[offset + i] != 0) h.Symbols[offs[lengths[offset + i]]++] = (short)i;
                return h;
            }
        }

        sealed class Reader
        {
            readonly byte[] _src; int _pos; readonly int _end; int _bitBuf, _bitCnt;
            public Reader(byte[] src, int pos, int end) { _src = src; _pos = pos; _end = end; }

            public int Bits(int need)
            {
                int val = _bitBuf;
                while (_bitCnt < need)
                {
                    if (_pos >= _end) throw new InvalidDataException("deflate stream ends early");
                    val |= _src[_pos++] << _bitCnt;
                    _bitCnt += 8;
                }
                _bitBuf = val >> need;
                _bitCnt -= need;
                return val & ((1 << need) - 1);
            }

            public void AlignToByte() { _bitBuf = 0; _bitCnt = 0; }
            public int Pos { get { return _pos; } set { _pos = value; } }
            public byte[] Src { get { return _src; } }

            public int Decode(Huffman h)
            {
                int code = 0, first = 0, index = 0;
                for (int len = 1; len < 16; len++)
                {
                    code |= Bits(1);
                    int count = h.Counts[len];
                    if (code - count < first) return h.Symbols[index + (code - first)];
                    index += count; first += count; first <<= 1; code <<= 1;
                }
                throw new InvalidDataException("bad huffman code");
            }
        }

        /// <summary>Inflates a zlib stream (2-byte header, deflate data, adler32), as PNG IDAT carries.</summary>
        public static byte[] Zlib(byte[] data, int expectedSize)
        {
            if (data.Length < 2 || (data[0] & 0x0F) != 8) throw new InvalidDataException("not a zlib stream");
            return Raw(data, 2, data.Length, expectedSize);
        }

        public static byte[] Raw(byte[] src, int start, int end, int expectedSize)
        {
            var output = new byte[Math.Max(expectedSize, 1024)];
            int outPos = 0;
            var r = new Reader(src, start, end);
            Huffman fixedLit = null, fixedDist = null;
            int last;
            do
            {
                last = r.Bits(1);
                int type = r.Bits(2);
                if (type == 0)
                {
                    r.AlignToByte();
                    int p = r.Pos;
                    int len = src[p] | (src[p + 1] << 8);
                    p += 4;
                    Ensure(ref output, outPos + len);
                    Buffer.BlockCopy(src, p, output, outPos, len);
                    outPos += len; r.Pos = p + len;
                }
                else if (type == 1 || type == 2)
                {
                    Huffman lit, dist;
                    if (type == 1)
                    {
                        if (fixedLit == null)
                        {
                            var l = new byte[288];
                            for (int i = 0; i < 144; i++) l[i] = 8;
                            for (int i = 144; i < 256; i++) l[i] = 9;
                            for (int i = 256; i < 280; i++) l[i] = 7;
                            for (int i = 280; i < 288; i++) l[i] = 8;
                            fixedLit = Huffman.Build(l, 0, 288);
                            var d = new byte[30];
                            for (int i = 0; i < 30; i++) d[i] = 5;
                            fixedDist = Huffman.Build(d, 0, 30);
                        }
                        lit = fixedLit; dist = fixedDist;
                    }
                    else
                    {
                        int nlen = r.Bits(5) + 257, ndist = r.Bits(5) + 1, ncode = r.Bits(4) + 4;
                        var lengths = new byte[320];
                        for (int i = 0; i < ncode; i++) lengths[CodeLenOrder[i]] = (byte)r.Bits(3);
                        Huffman lencode = Huffman.Build(lengths, 0, 19);
                        Array.Clear(lengths, 0, lengths.Length);
                        int idx = 0;
                        while (idx < nlen + ndist)
                        {
                            int sym = r.Decode(lencode);
                            if (sym < 16) { lengths[idx++] = (byte)sym; continue; }
                            int rep; byte val = 0;
                            if (sym == 16) { if (idx == 0) throw new InvalidDataException("repeat with no previous length"); val = lengths[idx - 1]; rep = 3 + r.Bits(2); }
                            else if (sym == 17) rep = 3 + r.Bits(3);
                            else rep = 11 + r.Bits(7);
                            if (idx + rep > nlen + ndist) throw new InvalidDataException("too many lengths");
                            while (rep-- > 0) lengths[idx++] = val;
                        }
                        lit = Huffman.Build(lengths, 0, nlen);
                        dist = Huffman.Build(lengths, nlen, ndist);
                    }
                    while (true)
                    {
                        int sym = r.Decode(lit);
                        if (sym < 256)
                        {
                            if (outPos >= output.Length) Ensure(ref output, outPos + 1);
                            output[outPos++] = (byte)sym;
                        }
                        else if (sym == 256) break;
                        else
                        {
                            sym -= 257;
                            if (sym >= 29) throw new InvalidDataException("bad length symbol");
                            int len = LenBase[sym] + r.Bits(LenExtra[sym]);
                            int ds = r.Decode(dist);
                            if (ds >= 30) throw new InvalidDataException("bad distance symbol");
                            int d = DistBase[ds] + r.Bits(DistExtra[ds]);
                            if (d > outPos) throw new InvalidDataException("distance too far back");
                            Ensure(ref output, outPos + len);
                            int from = outPos - d;
                            for (int i = 0; i < len; i++) output[outPos++] = output[from + i];
                        }
                    }
                }
                else throw new InvalidDataException("bad deflate block type");
            } while (last == 0);
            if (outPos != output.Length) Array.Resize(ref output, outPos);
            return output;
        }

        static void Ensure(ref byte[] buf, int size)
        {
            if (size <= buf.Length) return;
            int n = buf.Length * 2;
            while (n < size) n *= 2;
            Array.Resize(ref buf, n);
        }
    }
}
