using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using WzComparerR2.WzLib;

namespace WzComparerR2.SQLite
{
    internal static class WzValueConverter
    {
        internal static object Convert(object value, PalettePngEncoder encoder, CancellationToken cancellationToken)
        {
            switch (value)
            {
                case null:
                case IMapleStoryFile:
                case Wz_Directory:
                case Wz_Image:
                    return DBNull.Value;
                case string text:
                    return MojibakeRepair.Repair(text);
                case bool or byte or sbyte or short or ushort or int or uint or long or ulong
                    or float or double or decimal or byte[]:
                    return value;
                case Wz_Vector vector:
                    return Coordinates(vector);
                case Wz_Convex convex:
                    return "[" + string.Join(",", convex.Points.Select(Coordinates)) + "]";
                case Wz_Uol link:
                    return link.Uol;
                case Wz_Png png:
                    return EncodePng(png, encoder, cancellationToken);
                case Wz_Sound sound when sound.ExtractSound() is byte[] audio:
                    return audio;
                case IMapleStoryBlob blob:
                    byte[] bytes = new byte[blob.Length];
                    blob.CopyTo(bytes, 0);
                    return bytes;
                default:
                    throw new NotSupportedException($"Unsupported WZ value type: {value.GetType().FullName}.");
            }
        }

        private static string Coordinates(Wz_Vector point) =>
            FormattableString.Invariant($"[{point.X},{point.Y}]");

        private static byte[] EncodePng(Wz_Png png, PalettePngEncoder encoder, CancellationToken cancellationToken)
        {
#if NET6_0_OR_GREATER
            if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1))
                throw new PlatformNotSupportedException("PNG 导出需要 Windows GDI+。");
#endif
            using var output = new MemoryStream();
            if (png.ActualPages == 1)
            {
                using var bitmap = png.ExtractPng(0);
                encoder.Save(bitmap, output, cancellationToken);
            }
            else
            {
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                // GDI+ needs a seekable output stream; ZIP entries are forward-only.
                using var buffer = new MemoryStream();
                for (int page = 0; page < png.ActualPages; page++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    buffer.SetLength(0);
                    using var bitmap = png.ExtractPng(page);
                    encoder.Save(bitmap, buffer, cancellationToken);
                    string name = FormattableString.Invariant($"{page:D4}.png");
                    using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
                    buffer.WriteTo(entry);
                }
            }
            return output.ToArray();
        }
    }
}