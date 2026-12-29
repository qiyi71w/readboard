using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using OpenCvSharp;

namespace readboard
{
    internal enum BoardFrameKind : byte { Missing, Key, Delta, Repeat }

    internal sealed record DecodedBoardFrame(Guid Session, long Number, long UtcTicks, long ElapsedTicks,
        BoardFrameKind Kind, int Width, int Height, ReadOnlyMemory<byte> Pixels);

    // One independently verifiable group. Only consecutive captures may share a baseline.
    internal sealed class BoardFrameGroup
    {
        private const int Magic = 0x01474252; // RBG + version 1
        private const int SparseMagic = 0x02474252; // journal frame numbers can skip unselected captures
        private readonly bool sparse;
        private const int MaxRecords = 32;
        private const int MaxGroupBytes = 64 * 1024 * 1024;
        private const int Block = 48; // 16 packed RGB pixels
        private const int RecordHeader = 3 * sizeof(long) + 1 + sizeof(int);
        private readonly MemoryStream data = new();
        private readonly Guid session;
        private RecordedFrame previous;
        private int keyBytes;

        public BoardFrameGroup(Guid session, bool sparse = false)
        {
            this.session = session;
            this.sparse = sparse;
        }

        internal long Size => data.Length + SHA256.HashSizeInBytes;
        internal HistoryRange Range { get; private set; }
        internal long LastNumber => previous.Number;

        public long FirstNumber { get; private set; }
        public bool Empty => Range.Count == 0;
        public bool Full => Range.Count == MaxRecords || (!Empty && previous.Pixels == null);

        public bool TryAppend(RecordedFrame frame)
        {
            if (Full || (!Empty && (sparse ? frame.Number <= previous.Number : frame.Number != previous.Number + 1)))
                return false;

            BoardFrameKind kind;
            ReadOnlySpan<byte> payload = default;
            if (frame.Pixels == null)
                kind = BoardFrameKind.Missing;
            else if (Empty)
            {
                kind = BoardFrameKind.Key;
                MemoryStream png = EncodePng(frame);
                payload = png.GetBuffer().AsSpan(0, (int)png.Length);
                keyBytes = payload.Length;
            }
            else
            {
                if (frame.Region != previous.Region)
                    return false;
                MemoryStream delta = EncodeDelta(previous.Pixels, frame.Pixels, keyBytes);
                if (delta == null)
                    return false;
                payload = delta.GetBuffer().AsSpan(0, (int)delta.Length);
                kind = payload.IsEmpty ? BoardFrameKind.Repeat : BoardFrameKind.Delta;
            }

            if (data.Length + RecordHeader + payload.Length + SHA256.HashSizeInBytes > MaxGroupBytes)
                return false;
            using BinaryWriter writer = new(data, System.Text.Encoding.UTF8, leaveOpen: true);
            if (Empty)
            {
                FirstNumber = frame.Number;
                writer.Write(sparse ? SparseMagic : Magic);
                writer.Write(session.ToByteArray());
                writer.Write(frame.Region.Source.Width);
                writer.Write(frame.Region.Source.Height);
            }
            writer.Write(frame.Number);
            writer.Write(frame.UtcTicks);
            writer.Write(frame.ElapsedTicks);
            writer.Write((byte)kind);
            writer.Write(payload.Length);
            writer.Write(payload);
            Range = Range.Include(frame.UtcTicks, frame.Pixels != null);
            previous = frame;
            return true;
        }

        public void WriteTo(Stream destination) => WriteTo(destination, null);

        // A managed file without its digest is never a committed group. Check permission
        // after the slow write, immediately before appending that final seal.
        internal bool WriteTo(Stream destination, Func<bool> cancelled)
        {
            if (Empty)
                throw new InvalidOperationException();
            ReadOnlySpan<byte> bytes = data.GetBuffer().AsSpan(0, (int)data.Length);
            destination.Write(bytes);
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(bytes, digest);
            if (cancelled != null)
            {
                destination.Flush();
                if (cancelled())
                    return false;
            }
            destination.Write(digest);
            return true;
        }

        private static MemoryStream EncodePng(RecordedFrame frame)
        {
            Rectangle bounds = frame.Region.Source;
            using Bitmap image = new(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            BitmapData bits = image.LockBits(new Rectangle(0, 0, bounds.Width, bounds.Height),
                ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                using Mat rgb = Mat.FromPixelData(bounds.Height, bounds.Width, MatType.CV_8UC3, frame.Pixels);
                using Mat bgr = Mat.FromPixelData(bounds.Height, bounds.Width, MatType.CV_8UC3, bits.Scan0, bits.Stride);
                Cv2.CvtColor(rgb, bgr, ColorConversionCodes.RGB2BGR);
            }
            finally
            {
                image.UnlockBits(bits);
            }
            MemoryStream png = new();
            image.Save(png, ImageFormat.Png);
            return png;
        }

        private static MemoryStream EncodeDelta(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, int limit)
        {
            MemoryStream output = new();
            int offset = before.CommonPrefixLength(after);
            if (offset == after.Length)
                return output;

            Span<byte> block = stackalloc byte[sizeof(int) + Block];
            int changed = 0;
            using (DeflateStream deflate = new(output, CompressionLevel.Fastest, leaveOpen: true))
            {
                while (offset < after.Length)
                {
                    offset -= offset % Block;
                    int length = Math.Min(Block, after.Length - offset);
                    changed += length;
                    if (changed > after.Length / 2 || output.Length >= limit)
                        return null;
                    BinaryPrimitives.WriteInt32LittleEndian(block, offset);
                    after.Slice(offset, length).CopyTo(block[sizeof(int)..]);
                    deflate.Write(block[..(sizeof(int) + length)]);
                    offset += length;
                    offset += before[offset..].CommonPrefixLength(after[offset..]);
                }
            }
            return output.Length < limit ? output : null;
        }

        public static IEnumerable<DecodedBoardFrame> Read(string path) => Read(path, false);

        internal static IEnumerable<DecodedBoardFrame> Read(string path, bool managed)
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (managed && file.Length == 0)
                yield break;
            if (file.Length <= 28 + SHA256.HashSizeInBytes || file.Length > MaxGroupBytes)
                throw new InvalidDataException();
            byte[] data = GC.AllocateUninitializedArray<byte>((int)file.Length - SHA256.HashSizeInBytes);
            file.ReadExactly(data);
            byte[] digest = new byte[SHA256.HashSizeInBytes];
            file.ReadExactly(digest);
            if (!SHA256.HashData(data).AsSpan().SequenceEqual(digest))
                throw new InvalidDataException();

            using MemoryStream stream = new(data, writable: false);
            using BinaryReader reader = new(stream);
            int version = reader.ReadInt32();
            if (version != SparseMagic && (managed || version != Magic))
                throw new InvalidDataException();
            Guid session = new(reader.ReadBytes(16));
            int width = reader.ReadInt32();
            int height = reader.ReadInt32();
            byte[] pixels = null;
            long number = 0;
            long elapsed = 0;
            for (int i = 0; stream.Position < stream.Length; i++)
            {
                if (i >= MaxRecords || stream.Length - stream.Position < RecordHeader)
                    throw new InvalidDataException();
                long current = reader.ReadInt64();
                long utc = reader.ReadInt64();
                long relative = reader.ReadInt64();
                BoardFrameKind kind = (BoardFrameKind)reader.ReadByte();
                int size = reader.ReadInt32();
                if (current <= number || (version == Magic && i > 0 && current != number + 1) || relative < elapsed
                    || utc < 0 || utc > DateTime.MaxValue.Ticks || size < 0 || size > stream.Length - stream.Position)
                    throw new InvalidDataException();
                int start = (int)stream.Position;
                stream.Position += size;
                switch (kind)
                {
                    case BoardFrameKind.Key when i == 0:
                        pixels = DecodePng(data.AsSpan(start, size), width, height);
                        break;
                    case BoardFrameKind.Delta when pixels != null && size > 0:
                        pixels = ApplyDelta(pixels, new MemoryStream(data, start, size, writable: false));
                        break;
                    case BoardFrameKind.Repeat when pixels != null && size == 0:
                        break;
                    case BoardFrameKind.Missing when size == 0 && stream.Position == stream.Length:
                        pixels = null;
                        width = height = 0;
                        break;
                    default:
                        throw new InvalidDataException();
                }
                number = current;
                elapsed = relative;
                yield return new DecodedBoardFrame(session, current, utc, relative, kind, width, height, pixels);
            }
        }

        private static byte[] DecodePng(ReadOnlySpan<byte> png, int width, int height)
        {
            if (width <= 0 || height <= 0 || (long)width * height > RecordedFrame.MaxPixels
                || png.Length < 33 || png[0] != 0x89 || !png[1..].StartsWith("PNG\r\n\u001a\n\0\0\0\rIHDR"u8)
                || png[24] != 8 || png[25] != 2
                || BinaryPrimitives.ReadInt32BigEndian(png[16..]) != width
                || BinaryPrimitives.ReadInt32BigEndian(png[20..]) != height)
                throw new InvalidDataException();
            using Mat bgr = Cv2.ImDecode(png, ImreadModes.Unchanged);
            if (bgr.Rows != height || bgr.Cols != width || bgr.Type() != MatType.CV_8UC3)
                throw new InvalidDataException();
            byte[] pixels = GC.AllocateUninitializedArray<byte>(width * height * 3);
            using Mat rgb = Mat.FromPixelData(height, width, MatType.CV_8UC3, pixels);
            Cv2.CvtColor(bgr, rgb, ColorConversionCodes.BGR2RGB);
            return pixels;
        }

        private static byte[] ApplyDelta(byte[] previous, Stream compressed)
        {
            byte[] pixels = (byte[])previous.Clone();
            using DeflateStream input = new(compressed, CompressionMode.Decompress);
            Span<byte> header = stackalloc byte[sizeof(int)];
            int end = 0;
            while (input.Read(header[..1]) != 0)
            {
                input.ReadExactly(header[1..]);
                int offset = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (offset < end || offset >= pixels.Length || offset % Block != 0)
                    throw new InvalidDataException();
                end = Math.Min(offset + Block, pixels.Length);
                input.ReadExactly(pixels.AsSpan(offset, end - offset));
            }
            if (end == 0)
                throw new InvalidDataException();
            return pixels;
        }
    }
}
