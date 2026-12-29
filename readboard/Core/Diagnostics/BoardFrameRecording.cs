using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace readboard
{
    // Region identity stays in memory. Never persist the HWND or screen coordinates.
    internal readonly record struct RecordedRegion(
        SyncMode Mode, IntPtr Window, int? Selection, Rectangle Source, Rectangle Screen);

    internal readonly record struct RecordedFrame(
        long Number, long UtcTicks, long ElapsedTicks, RecordedRegion Region, byte[] Pixels)
    {
        public const int MaxPixels = 4096 * 4096;

        public static RecordedFrame Capture(long number, long utcTicks, long elapsedTicks,
            BoardFrame frame, BoardViewport recognized, int? selection = null)
        {
            RecordedFrame missing = new(number, utcTicks, elapsedTicks, default, null);
            PixelBuffer image = frame?.PixelBuffer;
            PixelRect screen = frame?.Viewport?.ScreenBounds;
            if (image?.Pixels == null || image.Format != PixelBufferFormat.Rgb24 || screen == null || screen.IsEmpty
                || image.Width <= 0 || image.Height <= 0 || image.Stride < 3L * image.Width
                || (long)image.Stride * image.Height > image.Pixels.Length)
                return missing;

            // Foreground and background selection captures are already projected. Other
            // capture modes contain the window, not just the board recognized inside it.
            bool projected = frame.SyncMode is SyncMode.Foreground or SyncMode.Background;
            PixelRect source = projected ? frame.Viewport.SourceBounds : recognized?.SourceBounds;
            if (source == null || source.IsEmpty || (long)source.Width * source.Height > MaxPixels)
                return missing;
            if (projected)
            {
                if (source.Width != image.Width || source.Height != image.Height)
                    return missing;
            }
            else if (source.X < 0 || source.Y < 0 || source.Width > image.Width - source.X
                || source.Height > image.Height - source.Y
                || (source.Width == image.Width && source.Height == image.Height))
                return missing;

            RecordedRegion region = new(frame.SyncMode, frame.Window?.Handle ?? IntPtr.Zero, selection,
                new Rectangle(source.X, source.Y, source.Width, source.Height),
                new Rectangle(screen.X, screen.Y, screen.Width, screen.Height));
            int stride = source.Width * 3;
            // BuildFrame creates a fresh packed RGB array. Neither recognition nor
            // disposing the transient Bitmap changes that array.
            byte[] pixels = image.Pixels;
            if (!projected || image.Stride != stride || pixels.Length != stride * source.Height)
            {
                int start = projected ? 0 : source.Y * image.Stride + source.X * 3;
                pixels = GC.AllocateUninitializedArray<byte>(stride * source.Height);
                for (int row = 0; row < source.Height; row++)
                    image.Pixels.AsSpan(start + row * image.Stride, stride).CopyTo(pixels.AsSpan(row * stride));
            }
            return new RecordedFrame(number, utcTicks, elapsedTicks, region, pixels);
        }
    }

    // One grant, one session. The normal host and the text logging switches never create one.
    internal sealed class BoardFrameRecording
    {
        private const int Capacity = 4;
        private readonly Channel<RecordedFrame> pending = Channel.CreateBounded<RecordedFrame>(
            new BoundedChannelOptions(Capacity) { SingleReader = true });
        private readonly Guid session = Guid.NewGuid();
        private readonly string directory;
        private readonly Action<string, string> move;
        private readonly TimeProvider clock;
        private readonly long started;
        private readonly Task worker;
        private readonly object enqueue = new();
        private long number;
        private volatile bool revoked;

        private BoardFrameRecording(string directory, TimeProvider clock, Action<string, string> move)
        {
            this.directory = directory;
            this.move = move;
            this.clock = clock;
            started = clock.GetTimestamp();
            worker = Task.Run(WriteGroupsAsync);
        }

        public static BoardFrameRecording StartAuthorized(string directory, TimeProvider clock = null,
            Action<string, string> move = null)
        {
            return new BoardFrameRecording(directory, clock ?? TimeProvider.System, move ?? File.Move);
        }

        public bool TryRecord(BoardFrame frame, BoardViewport recognized, int? selection = null)
        {
            lock (enqueue)
            {
                if (revoked || worker.IsCompleted)
                    return false;
                // A rejected number is a gap: the next accepted frame must stand alone.
                number++;
                if (pending.Reader.Count == Capacity)
                    return false;
                return pending.Writer.TryWrite(RecordedFrame.Capture(number, clock.GetUtcNow().UtcTicks,
                    clock.GetElapsedTime(started).Ticks, frame, recognized, selection));
            }
        }

        public Task CompleteAsync()
        {
            pending.Writer.TryComplete();
            return worker;
        }

        public Task RevokeAsync()
        {
            revoked = true;
            return CompleteAsync();
        }

        private async Task WriteGroupsAsync()
        {
            BoardFrameGroup group = new(session);
            await foreach (RecordedFrame frame in pending.Reader.ReadAllAsync())
            {
                if (revoked)
                    continue;
                if (!group.TryAppend(frame))
                {
                    Publish(group);
                    group = new BoardFrameGroup(session);
                    group.TryAppend(frame);
                }
                if (group.Full)
                {
                    Publish(group);
                    group = new BoardFrameGroup(session);
                }
            }
            if (!group.Empty)
                Publish(group);
        }

        private void Publish(BoardFrameGroup group)
        {
            if (revoked)
                return;
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, $"{session:N}-{group.FirstNumber:D20}.rbg");
            Publish(group, path, move, () => revoked);
        }

        internal static bool Publish(BoardFrameGroup group, string path, Action<string, string> move, Func<bool> cancelled)
        {
            string staging = path + ".part";
            // Windows allows the rename but denies readers until the decision below.
            // Neither the capture path nor the revoking caller waits on this handle.
            using FileStream output = new(staging, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
            bool moved = false;
            try
            {
                group.WriteTo(output);
                output.Flush();
                if (cancelled())
                    return false;
                move(staging, path);
                moved = true;
                // The volatile read commits this group against RevokeAsync. If revocation
                // won during the rename, mark only this file for deletion before close.
                if (!cancelled())
                    return true;
                File.Delete(path);
                return false;
            }
            finally
            {
                if (!moved)
                    File.Delete(staging);
            }
        }
    }
}
