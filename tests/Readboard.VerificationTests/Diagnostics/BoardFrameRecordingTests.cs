using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using readboard;
using Readboard.VerificationTests.Support;
using Xunit;

namespace Readboard.VerificationTests.Diagnostics
{
    public sealed class BoardFrameRecordingTests : IDisposable
    {
        private readonly string directory = Directory.CreateTempSubdirectory().FullName;
        private string[] Groups => Directory.GetFiles(directory, "*.rbg").Order().ToArray();
        public void Dispose() => Directory.Delete(directory, recursive: true);

        private static BoardFrame Board(int seed, int x = 10, int width = 61)
        {
            const int height = 31;
            byte[] pixels = new byte[width * height * 3];
            new Random(seed).NextBytes(pixels);
            return new BoardFrame
            {
                SyncMode = SyncMode.Background,
                PixelBuffer = new PixelBuffer { Width = width, Height = height, Stride = width * 3, Pixels = pixels },
                Viewport = new BoardViewport
                {
                    SourceBounds = new PixelRect(4, 7, width, height),
                    ScreenBounds = new PixelRect(x, 22, width, height)
                }
            };
        }

        [Fact]
        public async Task SelectedPixelsSurviveAnOddWidthTailAndMissingCaptureBreaksTheChain()
        {
            BoardFrame first = Board(1);
            BoardFrame changed = Board(1);
            changed.PixelBuffer.Pixels[^1] ^= 1;
            BoardFrameRecording recording = BoardFrameRecording.StartAuthorized(directory);
            Assert.True(recording.TryRecord(first, first.Viewport));
            Assert.True(recording.TryRecord(changed, changed.Viewport));
            Assert.True(recording.TryRecord(null, null));
            Assert.True(recording.TryRecord(changed, changed.Viewport));
            await VerificationCompletion.WaitAsync(recording.CompleteAsync(), "Frame recording did not drain.");

            Assert.Equal(2, Groups.Length);
            DecodedBoardFrame[] frames = Groups.SelectMany(BoardFrameGroup.Read).ToArray();
            Assert.Equal(new long[] { 1, 2, 3, 4 }, frames.Select(f => f.Number));
            Assert.Equal(new[] { BoardFrameKind.Key, BoardFrameKind.Delta, BoardFrameKind.Missing, BoardFrameKind.Key },
                frames.Select(f => f.Kind));
            Assert.Equal(first.PixelBuffer.Pixels, frames[0].Pixels.ToArray());
            Assert.Equal(changed.PixelBuffer.Pixels, frames[1].Pixels.ToArray());
            Assert.True(frames[2].Pixels.IsEmpty);
            Assert.Equal(changed.PixelBuffer.Pixels, frames[3].Pixels.ToArray());
            Assert.All(frames, f => Assert.Equal(frames[0].Session, f.Session));

            byte[] damaged = File.ReadAllBytes(Groups[0]);
            damaged[damaged.Length / 2] ^= 1;
            File.WriteAllBytes(Groups[0], damaged);
            Assert.Throws<InvalidDataException>(() => BoardFrameGroup.Read(Groups[0]).ToArray());
            Assert.Equal(changed.PixelBuffer.Pixels, Assert.Single(BoardFrameGroup.Read(Groups[1])).Pixels.ToArray());
        }

        [Fact]
        public async Task NativeWindowRequiresAResolvedCropAndNeverStoresSurroundingPixels()
        {
            BoardFrame frame = Board(2);
            frame.SyncMode = SyncMode.Fox;
            frame.Viewport.SourceBounds = new PixelRect(0, 0, 61, 31);
            BoardFrameRecording recording = BoardFrameRecording.StartAuthorized(directory);
            Assert.True(recording.TryRecord(frame, null));
            Assert.True(recording.TryRecord(frame, frame.Viewport));
            Assert.True(recording.TryRecord(frame, new BoardViewport { SourceBounds = new PixelRect(7, 3, 19, 21) }));
            await VerificationCompletion.WaitAsync(recording.CompleteAsync(), "Frame recording did not drain.");
            DecodedBoardFrame[] frames = Groups.SelectMany(BoardFrameGroup.Read).ToArray();
            Assert.Equal(BoardFrameKind.Missing, frames[0].Kind);
            Assert.Equal(BoardFrameKind.Missing, frames[1].Kind);
            Assert.Equal(19, frames[2].Width);
            Assert.Equal(21, frames[2].Height);
            for (int y = 0; y < 21; y++)
                Assert.True(frames[2].Pixels.Span.Slice(y * 57, 57).SequenceEqual(
                    frame.PixelBuffer.Pixels.AsSpan(((y + 3) * 61 + 7) * 3, 57)));
        }

        [Fact]
        public async Task SelectionResizeTranslationAndReplacementEachStartIndependentGroups()
        {
            BoardFrameRecording recording = BoardFrameRecording.StartAuthorized(directory);
            Assert.True(recording.TryRecord(Board(1), null, 7));
            Assert.True(recording.TryRecord(Board(1, x: 11), null, 7));
            Assert.True(recording.TryRecord(Board(1, x: 11), null, 8));
            Assert.True(recording.TryRecord(Board(1, x: 11, width: 62), null, 8));
            await VerificationCompletion.WaitAsync(recording.CompleteAsync(), "Frame recording did not drain.");
            Assert.Equal(4, Groups.Length);
            Assert.All(Groups, path => Assert.Equal(BoardFrameKind.Key, Assert.Single(BoardFrameGroup.Read(path)).Kind));
        }

        [Fact]
        public async Task RevocationDiscardsTheOpenGroupAndCannotBeRearmed()
        {
            BoardFrameRecording old = BoardFrameRecording.StartAuthorized(directory);
            Assert.True(old.TryRecord(Board(9), null));
            await VerificationCompletion.WaitAsync(old.RevokeAsync(), "Frame revocation did not finish.");
            Assert.False(old.TryRecord(Board(8), null));
            Assert.Empty(Directory.GetFiles(directory));
            BoardFrameRecording current = BoardFrameRecording.StartAuthorized(directory);
            Assert.True(current.TryRecord(Board(7), null));
            await VerificationCompletion.WaitAsync(current.CompleteAsync(), "Frame recording did not drain.");
            var saved = Assert.Single(BoardFrameGroup.Read(Assert.Single(Groups)));
            Assert.Equal(BoardFrameKind.Key, saved.Kind);
            Assert.Equal(Board(7).PixelBuffer.Pixels, saved.Pixels.ToArray());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RevocationDuringRenameKeepsOnlyConfirmedGroups(bool pauseAfterMove)
        {
            using ManualResetEventSlim paused = new();
            using ManualResetEventSlim resume = new();
            int moves = 0;
            string unconfirmed = null;
            BoardFrameRecording recording = BoardFrameRecording.StartAuthorized(directory, move: (source, destination) =>
            {
                if (++moves == 2)
                {
                    unconfirmed = destination;
                    if (pauseAfterMove)
                        File.Move(source, destination);
                    paused.Set();
                    VerificationCompletion.Wait(resume, "Rename was not released.");
                    if (pauseAfterMove)
                        return;
                }
                File.Move(source, destination);
            });
            try
            {
                Assert.True(recording.TryRecord(Board(1), null));
                Assert.True(recording.TryRecord(null, null));
                Assert.True(recording.TryRecord(Board(2), null));
                Assert.True(recording.TryRecord(null, null));
                VerificationCompletion.Wait(paused, "Second group did not reach rename.");
                if (pauseAfterMove)
                {
                    Assert.True(File.Exists(unconfirmed));
                    Assert.Throws<IOException>(() => BoardFrameGroup.Read(unconfirmed).ToArray());
                }
                Assert.True(recording.TryRecord(Board(3), null));
                Task revoked = recording.RevokeAsync();
                Assert.False(recording.TryRecord(Board(4), null));
                Assert.False(revoked.IsCompleted);
                resume.Set();
                await VerificationCompletion.WaitAsync(revoked, "Revocation did not settle pending files.");
                var confirmed = BoardFrameGroup.Read(Assert.Single(Directory.GetFiles(directory))).First();
                Assert.Equal(Board(1).PixelBuffer.Pixels, confirmed.Pixels.ToArray());
                var next = BoardFrameRecording.StartAuthorized(directory);
                Assert.True(next.TryRecord(Board(5), null));
                await VerificationCompletion.WaitAsync(next.CompleteAsync(), "New permission did not drain.");
                var fresh = Assert.Single(Groups.SelectMany(BoardFrameGroup.Read), f => f.Session != confirmed.Session);
                Assert.Equal(Board(5).PixelBuffer.Pixels, fresh.Pixels.ToArray());
            }
            finally
            {
                resume.Set();
                await VerificationCompletion.WaitAsync(recording.RevokeAsync(), "Writer did not exit.");
            }
        }

        [Fact]
        public void RepeatIsSharedButTheChainCannotCrossALostNumberOrTheGroupLimit()
        {
            BoardFrame frame = Board(17);
            BoardFrameGroup group = new(Guid.NewGuid());
            RecordedFrame sample = RecordedFrame.Capture(1, 100, 0, frame, frame.Viewport);
            Assert.True(group.TryAppend(sample));
            Assert.False(group.TryAppend(sample with { Number = 3 }));
            for (int i = 2; i <= 32; i++)
                Assert.True(group.TryAppend(sample with { Number = i, ElapsedTicks = i }));
            Assert.False(group.TryAppend(sample with { Number = 33 }));
            string path = Path.Combine(directory, "repeat.rbg");
            using (Stream file = File.Create(path))
                group.WriteTo(file);
            var frames = BoardFrameGroup.Read(path).ToArray();
            Assert.Equal(32, frames.Length);
            Assert.Equal(32, frames[^1].ElapsedTicks);
            Assert.All(frames.Skip(1), f =>
            {
                Assert.Equal(BoardFrameKind.Repeat, f.Kind);
                Assert.Equal(frames[0].Pixels, f.Pixels);
            });
        }

        [Fact]
        public async Task AShiftWithWidespreadChangesRestartsTheGroup()
        {
            BoardFrame original = Board(8);
            BoardFrame shifted = Board(8);
            Array.Copy(original.PixelBuffer.Pixels, 0, shifted.PixelBuffer.Pixels, 3, original.PixelBuffer.Pixels.Length - 3);
            BoardFrameRecording recording = BoardFrameRecording.StartAuthorized(directory);
            Assert.True(recording.TryRecord(original, null));
            Assert.True(recording.TryRecord(shifted, null));
            await VerificationCompletion.WaitAsync(recording.CompleteAsync(), "Frame recording did not drain.");
            Assert.Equal(2, Groups.Length);
            var next = Assert.Single(BoardFrameGroup.Read(Groups[1]));
            Assert.Equal(BoardFrameKind.Key, next.Kind);
            Assert.Equal(shifted.PixelBuffer.Pixels, next.Pixels.ToArray());
        }
    }
}
