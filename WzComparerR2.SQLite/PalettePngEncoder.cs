using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Threading;

namespace WzComparerR2.SQLite
{
    // One instance per traversal. No shared mutable state between exports.
    internal sealed class PalettePngEncoder : IDisposable
    {
        private const int SkipPalettePixelThreshold = 100;
        private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
        private readonly Dictionary<int, byte> colors = new Dictionary<int, byte>(256);
        private readonly byte[] palette = new byte[256 * 3];
        private readonly byte[] alpha = new byte[256];
        private readonly byte[] header = new byte[13];
        private readonly byte[] chunk = new byte[8];
        private readonly Crc32 crc = new Crc32();
        private readonly MemoryStream compressed = new MemoryStream();
        private int[] pixels = Array.Empty<int>();
        private byte[] indices = Array.Empty<byte>();
        private byte[] row = Array.Empty<byte>();
        private int alphaLength;

        public void Dispose() => compressed.Dispose();

        public void Save(Bitmap bitmap, Stream output, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
            {
                // Do not convert high precision or packed source formats to RGBA8.
                bitmap.Save(output, ImageFormat.Png);
                return;
            }

            int width = bitmap.Width, height = bitmap.Height;
            if (pixels.Length < width) pixels = new int[width];
            int depth;
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, bitmap.PixelFormat);
            try
            {
                depth = (long)width * height <= SkipPalettePixelThreshold ? 0 : BuildPalette(data, token);
                Compress(data, depth, token);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            output.Write(Signature, 0, Signature.Length);
            BinaryPrimitives.WriteInt32BigEndian(header, width);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
            header[8] = depth == 0 ? (byte)8 : (byte)depth;
            header[9] = depth == 0 ? (byte)6 : (byte)3;
            WriteChunk(output, "IHDR"u8, header, header.Length);
            if (depth != 0)
            {
                WriteChunk(output, "PLTE"u8, palette, colors.Count * 3);
                if (alphaLength > 0) WriteChunk(output, "tRNS"u8, alpha, alphaLength);
            }
            WriteChunk(output, "IDAT"u8, compressed.GetBuffer(), checked((int)compressed.Length));
            WriteChunk(output, "IEND"u8, Array.Empty<byte>(), 0);
        }

        // Returns zero for truecolor. Count distinct ARGB values, even when alpha is zero.
        private int BuildPalette(BitmapData data, CancellationToken token)
        {
            int width = data.Width, height = data.Height;
            int count = checked(width * height);
            if (indices.Length < count) indices = new byte[count];
            colors.Clear();
            alphaLength = 0;
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, 0, width);
                for (int x = 0; x < width; x++)
                {
                    int pixel = pixels[x];
                    if (!colors.TryGetValue(pixel, out byte index))
                    {
                        if (colors.Count == 256) return 0;
                        index = (byte)colors.Count;
                        colors.Add(pixel, index);
                        palette[index * 3] = (byte)(pixel >> 16);
                        palette[index * 3 + 1] = (byte)(pixel >> 8);
                        palette[index * 3 + 2] = (byte)pixel;
                        alpha[index] = (byte)(pixel >> 24);
                        if (alpha[index] != 255) alphaLength = index + 1;
                    }
                    indices[y * width + x] = index;
                }
            }

            int depth = colors.Count <= 2 ? 1 : colors.Count <= 4 ? 2 : colors.Count <= 16 ? 4 : 8;
            // Compare raw payloads including chunk overhead, without compressing twice.
            int overhead = 12 + 3 * colors.Count + (alphaLength == 0 ? 0 : 12 + alphaLength);
            long packedSize = ((width * (long)depth + 7) / 8) * height;
            return packedSize + overhead < count * 4L ? depth : 0;
        }

        private void Compress(BitmapData data, int depth, CancellationToken token)
        {
            int width = data.Width;
            int length = checked(1 + (depth == 0 ? width * 4 : (width * depth + 7) / 8));
            if (row.Length < length) row = new byte[length];
            compressed.SetLength(0);
#if NET6_0_OR_GREATER
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
#else
            // DeflateStream writes raw DEFLATE; PNG requires RFC 1950 framing.
            compressed.WriteByte(0x78);
            compressed.WriteByte(0x9c);
            uint a = 1, b = 0;
            using (var zlib = new DeflateStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
#endif
            {
                for (int y = 0; y < data.Height; y++)
                {
                    token.ThrowIfCancellationRequested();
                    // Byte zero is always filter None. Pack indices MSB first, padding each row.
                    if (depth == 0)
                    {
                        Marshal.Copy(data.Scan0 + y * data.Stride, pixels, 0, width);
                        for (int x = 0, p = 1; x < width; x++)
                        {
                            int pixel = pixels[x];
                            row[p++] = (byte)(pixel >> 16);
                            row[p++] = (byte)(pixel >> 8);
                            row[p++] = (byte)pixel;
                            row[p++] = (byte)(pixel >> 24);
                        }
                    }
                    else if (depth == 8)
                    {
                        Buffer.BlockCopy(indices, y * width, row, 1, width);
                    }
                    else
                    {
                        Array.Clear(row, 1, length - 1);
                        for (int x = 0; x < width; x++)
                        {
                            int bit = x * depth;
                            row[1 + bit / 8] |= (byte)(indices[y * width + x] << (8 - depth - bit % 8));
                        }
                    }
                    zlib.Write(row, 0, length);
#if !NET6_0_OR_GREATER
                    for (int i = 0; i < length; i++)
                    {
                        a = (a + row[i]) % 65521;
                        b = (b + a) % 65521;
                    }
#endif
                }
            }
#if !NET6_0_OR_GREATER
            BinaryPrimitives.WriteUInt32BigEndian(chunk, (b << 16) | a);
            compressed.Write(chunk, 0, 4);
#endif
        }

        private void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] bytes, int length)
        {
            BinaryPrimitives.WriteInt32BigEndian(chunk, length);
            type.CopyTo(chunk.AsSpan(4));
            output.Write(chunk, 0, 8);
            output.Write(bytes, 0, length);
            crc.Reset();
            crc.Append(type);
            crc.Append(bytes.AsSpan(0, length));
            BinaryPrimitives.WriteUInt32BigEndian(chunk, crc.GetCurrentHashAsUInt32());
            output.Write(chunk, 0, 4);
        }
    }
}