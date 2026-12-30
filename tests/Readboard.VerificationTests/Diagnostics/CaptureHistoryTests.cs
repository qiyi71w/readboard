using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using readboard;
using Readboard.VerificationTests.Support;
using Xunit;

namespace Readboard.VerificationTests.Diagnostics
{
    public sealed class CaptureHistoryTests : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(root, true);

        private sealed class Clock : TimeProvider
        {
            internal long Seconds;
            public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
            public override long GetTimestamp() => Seconds * TimestampFrequency;
        }

        private static BoardFrame Board(int value)
        {
            byte[] pixels = new byte[3 * 64 * 64];
            new Random(9).NextBytes(pixels);
            pixels[0] = (byte)value;
            return new BoardFrame
            {
                SyncMode = SyncMode.Foreground,
                PixelBuffer = new PixelBuffer { Width = 64, Height = 64, Stride = 192, Pixels = pixels },
                Viewport = new BoardViewport
                {
                    SourceBounds = new PixelRect(0, 0, 64, 64),
                    ScreenBounds = new PixelRect(1, 2, 64, 64)
                }
            };
        }

        private IEnumerable<DecodedBoardFrame> ReadFrames() => Directory.GetFiles(root, "rb-*.rbg")
            .SelectMany(path =>
            {
                Assert.True(HistoryKey.TryParse(Path.GetFileName(path), out var key));
                return key.Read(root);
            }).OrderBy(f => f.Number);

        private static Task Flush(CaptureHistory history) =>
            VerificationCompletion.WaitAsync(history.FlushAsync(), "Image storage did not settle");

        [Fact]
        public async Task SelectedFramesFollowRecognitionFailuresPlacementAndClock()
        {
            Clock clock = new();
            var h = new CaptureHistory(root, 1, 1, clock);
            try
            {
                h.Set(1, "normal");
                void Capture(int i, int changes = 0) => h.Capture(1, i, Board(i), null, null, changes, false);
                Capture(1);
                Capture(2);
                Capture(3);
                Capture(4, 2);
                Capture(5);
                Capture(6);
                h.Placement();
                Capture(7);
                await Flush(h);
                Capture(8);
                for (int i = 9; i <= 17; i++)
                {
                    clock.Seconds++;
                    h.Capture(1, i, null, null, null, -1, true);
                }
                Capture(18);
                Capture(19);
                clock.Seconds += 60;
                Capture(20);
                await Flush(h);
                var frames = ReadFrames().ToArray();
                Assert.Equal(new long[] { 1, 3, 4, 6, 7, 8, 9, 18, 20 }, frames.Select(f => f.Number));
                Assert.True(frames.Single(f => f.Number == 9).Pixels.IsEmpty);
                foreach (var frame in frames.Where(f => f.Number != 9))
                    Assert.Equal(Board((int)frame.Number).PixelBuffer.Pixels, frame.Pixels.ToArray());
                Assert.Contains(" 9 621355968010000000 621355968090000000 ", h.Observe());
            }
            finally { await VerificationCompletion.WaitAsync(h.Close(), "Close"); }
        }

        [Fact]
        public async Task BoostEndsAtStopAndRevokeFencesAQueuedWriter()
        {
            using ManualResetEventSlim paused = new(), resume = new();
            var h = new CaptureHistory(root, 1, 1, move: (from, to) =>
            {
                File.Move(from, to);
                paused.Set();
                VerificationCompletion.Wait(resume, "Publish not released");
            });
            try
            {
                h.Set(1, "all");
                h.Capture(1, 1, Board(1), null, null, 0, false);
                h.Capture(1, 2, null, null, null, -1, true);
                VerificationCompletion.Wait(paused, "No publication");
                for (int i = 3; i < 100; i++)
                    h.Capture(1, i, Board(i), null, null, 0, false);
                Assert.Throws<IOException>(() => ReadFrames().ToArray());
                h.Set(2, "off");
                Assert.False(h.Set(1, "all"));
                resume.Set();
                await Flush(h);
                Assert.Empty(ReadFrames());
                h.Set(3, "all");
                h.Capture(1, 100, Board(1), null, null, 0, false);
                h.Capture(3, 101, Board(2), null, null, 0, false);
                h.Capture(3, 102, Board(3), null, null, 0, false);
                h.Capture(3, 103, Board(3), null, null, 0, false);
                h.StopSession();
                h.Capture(h.Permission, 104, Board(4), null, null, 0, false);
                h.Capture(h.Permission, 105, Board(5), null, null, 0, false);
                await Flush(h);
                Assert.Equal(new long[] { 101, 102, 104 }, ReadFrames().Select(f => f.Number));
                Assert.Contains(" 89 ", h.Observe());
            }
            finally
            {
                resume.Set();
                await VerificationCompletion.WaitAsync(h.Close(), "Close");
            }
        }
        [Fact]
        public async Task RestartIgnoresBrokenTailAndQuotaAndAgeRemoveWholeGroups()
        {
            var clock = new Clock();
            var h = new CaptureHistory(root, 3, 9, clock);
            string keep = Path.Combine(root, "user.rbg");
            File.WriteAllText(keep, "keep");
            try
            {
                h.Set(1, "all");
                for (int i = 1; i <= 3; i++)
                {
                    h.Capture(1, i, Board(i), null, null, 0, false);
                    await Flush(h);
                    clock.Seconds += 86400;
                }
                string[] paths = Directory.GetFiles(root, "rb-*").Order().ToArray();
                Assert.Equal(3, paths.Length);
                long limit = new FileInfo(paths[2]).Length + 200;
                await VerificationCompletion.WaitAsync(h.Close(), "Restart");
                using (var file = File.OpenWrite(paths[0]))
                    file.SetLength(15);
                File.WriteAllText(paths[0] + ".part", "unfinished");
                h = new CaptureHistory(root, 4, 8, clock);
                h.Set(1, "off");
                await Flush(h);
                Assert.Equal(new long[] { 2, 3 }, ReadFrames().Select(x => x.Number));
                Assert.False(File.Exists(paths[0] + ".part"));
                using (var reader = File.Open(paths[1], FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    h.Set(2, "off", limit);
                    await Flush(h);
                    Assert.Equal(3, Assert.Single(ReadFrames()).Number);
                    Assert.Equal('R', (char)reader.ReadByte());
                }
                h.Set(3, "all", 1024);
                h.Capture(3, 4, Board(4), null, null, 0, false);
                await Flush(h);
                Assert.Empty(ReadFrames());
                Assert.Contains(" limit ", h.Observe());
                h.Set(4, "normal", days: 1);
                h.Capture(4, 5, Board(5), null, null, 0, false);
                await Flush(h);
                Assert.Equal(5, Assert.Single(ReadFrames()).Number);
                clock.Seconds += 86401;
                await Flush(h);
                Assert.Empty(ReadFrames());
                h.Capture(4, 6, Board(6), null, null, 1, false);
                await Flush(h);
                h.Set(5, "clear");
                await Flush(h);
                Assert.Empty(ReadFrames());
                Assert.Equal("keep", File.ReadAllText(keep));
                Assert.False(File.Exists(Path.Combine(root, "history-v1.bin")));
            }
            finally { await VerificationCompletion.WaitAsync(h.Close(), "Close"); }
        }

        [Fact]
        public async Task RefusedPublicationReportsLostRangeAndResumesWithAnIndependentGroup()
        {
            int writes = 0;
            var h = new CaptureHistory(root, 1, 3, new Clock(), (from, to) =>
            {
                if (++writes == 1)
                    throw new UnauthorizedAccessException();
                File.Move(from, to);
            });
            try
            {
                h.Set(1, "all");
                h.Capture(1, 1, Board(1), null, null, 0, false);
                h.Capture(1, 2, Board(2), null, null, 0, false);
                await Flush(h);
                Assert.Contains(" storage ", h.Observe());
                Assert.Contains(" 2 621355968000000000 621355968000000000 ", h.Observe());
                Assert.Empty(Directory.GetFiles(root, "*.part"));
                h.Capture(1, 3, Board(3), null, null, 0, false);
                await Flush(h);
                Assert.Contains(" ready ", h.Observe());
                Assert.Equal(BoardFrameKind.Key, Assert.Single(ReadFrames()).Kind);
            }
            finally { await VerificationCompletion.WaitAsync(h.Close(), "Close"); }
        }
        private sealed class DelayedWrite(string path, Action afterWrite)
            : FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete)
        {
            public override void Write(ReadOnlySpan<byte> buffer)
            {
                base.Write(buffer);
                if (buffer.Length > 32)
                {
                    Flush();
                    afterWrite();
                }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task FailedReplacementRestoresThePriorGroupAfterDisplacement(bool revoke)
        {
            using ManualResetEventSlim pause = new(), resume = new();
            int writes = 0;
            var h = new CaptureHistory(root, 1, 3, create: path => new DelayedWrite(path, () =>
            {
                if (++writes != 2)
                    return;
                pause.Set();
                VerificationCompletion.Wait(resume, "Replacement not released");
                if (!revoke)
                    throw new IOException();
            }));
            try
            {
                h.Set(1, "all");
                h.Capture(1, 1, Board(1), null, null, 0, false);
                await Flush(h);
                long quota = new FileInfo(Directory.GetFiles(root, "*.rbg").Single()).Length + 512;
                h.Set(2, "all", quota);
                h.Capture(2, 2, Board(2), null, null, 0, false);
                Task drain = h.FlushAsync();
                VerificationCompletion.Wait(pause, "No unsealed image");
                Assert.InRange(Directory.GetFiles(root).Sum(path => new FileInfo(path).Length), 1, quota);
                if (revoke)
                    h.Set(3, "off", quota);
                resume.Set();
                await VerificationCompletion.WaitAsync(drain, "Replacement");
                await Flush(h);
                Assert.Equal(1, Assert.Single(ReadFrames()).Number);
                Assert.Equal("0", h.Observe().Split(' ')[15]);
            }
            finally
            {
                resume.Set();
                await VerificationCompletion.WaitAsync(h.Close(), "Close");
            }
        }

        [Fact]
        public async Task LateRecoveryAndWriteDenialHaveSeparateHealthAndDurableGaps()
        {
            var path = Path.Combine(root, "writer.lock");
            using var blocker = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var h = new CaptureHistory(root, 1, 1, move: (_, _) => throw new IOException());
            try
            {
                h.Set(1, "normal");
                await Flush(h);
                Assert.Contains(" storage ", h.Observe());
                blocker.Dispose();
                File.Delete(path);
                await Flush(h);
                Assert.Contains(" ready ", h.Observe());
                h.Capture(1, 1, Board(1), null, null, 0, false);
                await Flush(h);
                Assert.Contains(" storage ", h.Observe());
                await VerificationCompletion.WaitAsync(h.Close(), "Restart");
                h = new CaptureHistory(root, 2, 1);
                h.Set(1, "off");
                await Flush(h);
                Assert.Equal("1", h.Observe().Split(' ')[12]);
            }
            finally { await VerificationCompletion.WaitAsync(h.Close(), "Close"); }
        }

        [Fact]
        public async Task QuotaChangeAccountsForOldGrantWithoutWritingItsQueue()
        {
            using ManualResetEventSlim pause = new(), resume = new();
            var h = new CaptureHistory(root, 1, 1, new Clock(), (from, to) =>
            {
                pause.Set();
                VerificationCompletion.Wait(resume, "Replacement not released");
                File.Move(from, to);
            });
            try
            {
                h.Set(1, "all");
                h.Capture(1, 1, Board(1), null, null, 0, false);
                Task drain = h.FlushAsync();
                VerificationCompletion.Wait(pause, "No pending image");
                h.Capture(1, 2, Board(2), null, null, 0, false);
                h.Set(2, "all", 1L << 30);
                resume.Set();
                await VerificationCompletion.WaitAsync(drain, "Old grant");
                await Flush(h);
                Assert.Equal("2", h.Observe().Split(' ')[12]);
                Assert.Empty(ReadFrames());
            }
            finally
            {
                resume.Set();
                await VerificationCompletion.WaitAsync(h.Close(), "Close");
            }
        }

        [Fact]
        public async Task ImageCapabilityRequiresAcceptedConnectionAndFreshRequest()
        {
            Assert.True(LaunchOptions.TryParse(new[] { "yzy", " ", " ", " ", "1", "en", "1",
                "--log-dir", root, "--host-session-id", "host", "--logging-contract", "1",
                "--capture", "on" }, out var options));
            using var runtime = LoggingRuntime.Start(options);
            var sent = new List<string>();
            var controller = new LoggingHandshakeController(options, runtime, sent.Add);
            controller.EmitCapability();
            controller.TryHandleInbound($"readboardJournalOpen {options.ProcessSessionId} probe");
            string accept = sent.Last().Replace("Ready", "Accept");
            string id = $"{options.ProcessSessionId} {runtime.Run} 1";
            string open = "readboardHistoryOpen " + id + " 1";
            controller.TryHandleInbound(open);
            Assert.Equal(2, sent.Count);
            controller.TryHandleInbound(accept);
            controller.TryHandleInbound(open);
            Assert.StartsWith("readboardHistoryReady " + id + " 1 ", sent.Last());
            string nonce = sent.Last().Split(' ')[5];
            string set = $"readboardHistorySet {id} {nonce} ";
            Assert.EndsWith(" 2", sent.Last());
            int probes = sent.Count;
            controller.TryHandleInbound(set + "2 1 all 2147483648 7");
            Assert.Equal(probes, sent.Count);
            controller.BeginHistorySession();
            string enable = set + "2 1 all 2147483648 7 1";
            controller.TryHandleInbound(enable);
            Assert.Contains(" 2 1 all ", sent.Last());
            Assert.EndsWith(" 1", sent.Last());
            controller.TryHandleInbound(set + "3 2 all 1073741824 3 1");
            Assert.Contains(" 3 2 all ", sent.Last());
            controller.EndHistorySession();
            controller.TryHandleInbound(set + "4 3 all 1073741824 3 1");
            Assert.Contains(" 4 3 normal ", sent.Last());
            Assert.EndsWith(" 0", sent.Last());
            controller.BeginHistorySession();
            controller.TryHandleInbound(set + "5 4 all 536870912 5 1");
            Assert.Contains(" 5 4 normal ", sent.Last());
            Assert.Contains(" 536870912 5 ", sent.Last());
            Assert.EndsWith(" 2", sent.Last());
            controller.TryHandleInbound(set + "6 5 all 536870912 5 2");
            Assert.Contains(" 6 5 all ", sent.Last());
            controller.TryHandleInbound(set + "7 6 off 2147483648 7 0");
            int count = sent.Count;
            controller.TryHandleInbound(enable);
            controller.TryHandleInbound(set + "8 5 all 2147483648 7 2");
            Assert.Equal(count, sent.Count);
            Assert.Contains(" 7 6 off ", sent.Last());
            var history = controller.History;
            await Flush(history);
            string query = $"readboardHistoryQuery {id} {nonce} ";
            controller.TryHandleInbound(query + "8");
            count++;
            Assert.Equal(count, sent.Count);
            Assert.Equal($"readboardHistoryObserved {id} {nonce} 8 6 off ready 6 2147483648 7 " +
                "0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 2", sent.Last());
            controller.TryHandleInbound(query + "8");
            controller.TryHandleInbound(query + "7");
            Assert.Equal(count, sent.Count);
            controller.Disconnect();
            controller.TryHandleInbound(enable);
            Assert.Equal(count, sent.Count);
            await VerificationCompletion.WaitAsync(history.Close(), "Old image lease not released");
        }
    }
}
