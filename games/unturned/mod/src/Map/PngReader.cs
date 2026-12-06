using System;
using System.IO;

namespace TakaroUnturned.Map
{
    /// <summary>Decodes the non-interlaced 8-bit RGB/RGBA PNGs Unturned writes for Map.png and Chart.png into RGBA.</summary>
    public static class PngReader
    {
        public static byte[] DecodeRgba(byte[] png, out int width, out int height)
        {
            if (png.Length < 33 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47) throw new InvalidDataException("not a PNG");
            int pos = 8, colorType = -1, depth = 0, interlace = 0;
            width = height = 0;
            var idat = new MemoryStream();
            while (pos + 8 <= png.Length)
            {
                int len = BE(png, pos);
                string type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
                int data = pos + 8;
                if (data + len > png.Length) throw new InvalidDataException("truncated PNG chunk " + type);
                if (type == "IHDR")
                {
                    width = BE(png, data); height = BE(png, data + 4);
                    depth = png[data + 8]; colorType = png[data + 9]; interlace = png[data + 12];
                }
                else if (type == "IDAT") idat.Write(png, data, len);
                else if (type == "IEND") break;
                pos = data + len + 4;
            }
            if (depth != 8 || (colorType != 6 && colorType != 2) || interlace != 0)
                throw new InvalidDataException("unsupported PNG (depth " + depth + ", colour type " + colorType + ", interlace " + interlace + ")");
            int bpp = colorType == 6 ? 4 : 3, stride = width * bpp;
            byte[] raw = Inflate.Zlib(idat.ToArray(), (stride + 1) * height);
            if (raw.Length < (stride + 1) * height) throw new InvalidDataException("PNG image data too short");
            var rgba = new byte[width * height * 4];
            var prev = new byte[stride];
            var cur = new byte[stride];
            for (int y = 0; y < height; y++)
            {
                int rowStart = y * (stride + 1);
                int filter = raw[rowStart];
                Buffer.BlockCopy(raw, rowStart + 1, cur, 0, stride);
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                    switch (filter)
                    {
                        case 0: break;
                        case 1: cur[i] = (byte)(cur[i] + a); break;
                        case 2: cur[i] = (byte)(cur[i] + b); break;
                        case 3: cur[i] = (byte)(cur[i] + ((a + b) >> 1)); break;
                        case 4: cur[i] = (byte)(cur[i] + Paeth(a, b, c)); break;
                        default: throw new InvalidDataException("bad PNG filter " + filter);
                    }
                }
                int o = y * width * 4;
                if (bpp == 4) Buffer.BlockCopy(cur, 0, rgba, o, stride);
                else for (int x = 0; x < width; x++) { rgba[o + x * 4] = cur[x * 3]; rgba[o + x * 4 + 1] = cur[x * 3 + 1]; rgba[o + x * 4 + 2] = cur[x * 3 + 2]; rgba[o + x * 4 + 3] = 255; }
                byte[] t = prev; prev = cur; cur = t;
            }
            return rgba;
        }

        static int Paeth(int a, int b, int c)
        {
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        static int BE(byte[] b, int o) { return (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]; }
    }
}
