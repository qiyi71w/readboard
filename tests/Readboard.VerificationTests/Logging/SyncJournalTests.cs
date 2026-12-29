using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Readboard.VerificationTests.Protocol;
using Readboard.VerificationTests.Support;
using readboard;
using Xunit;

namespace Readboard.VerificationTests.Logging
{
    public sealed class SyncJournalTests
    {
        internal static JsonElement[] Read(MemoryLoggingFileSystem fs, string channel)
        {
            string root = Path.Combine(LoggingHarness.ContractRoot, "journal-v1");
            return fs.ListFiles(root).Where(p => Path.GetFileName(p).StartsWith(channel + ".") && p.EndsWith(".jsonl"))
                .SelectMany(p => fs.ReadAllText(p).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line))
                .Where(item => item.ValueKind != JsonValueKind.Null).ToArray();
        }

        [Fact]
        public async Task PhysicalSuccessIsNotConfirmationAndOnlyAnObservationCanRetry()
        {
            var fs = new MemoryLoggingFileSystem();
            using var game = new PendingMoveRequestHarness();
            using var runtime = LoggingHarness.AttachJournal(game.Coordinator, fs);
            game.Start();
            var move = game.Request(maxAttempts: 2);
            game.WaitForObservation();
            game.AdvanceMilliseconds(510);
            game.Observe(false);
            game.WaitForObservation();
            game.Observe(true);
            Assert.True((await VerificationCompletion.WaitAsync(move, "No verified result")).Success);
            runtime.Drain();
            var observations = Read(fs, "daily").Select(item => item.GetProperty("event").GetProperty("sync"))
                .Where(item => item.GetProperty("move").GetInt64() == 1)
                .Select(item => item.GetProperty("stage").GetString() + ":" + item.GetProperty("outcome").GetString());
            Assert.Equal(new[] { "pending:queued", "attempt:ok", "confirmation:retry", "attempt:ok",
                "confirmation:visible", "result:ok" }, observations);
        }

        [Fact]
        public void DetailFloodPreservesResultAndAttributesExcessSessionsToUnknown()
        {
            var fs = new MemoryLoggingFileSystem();
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(), fs);
            var link = runtime.Offer();
            runtime.Activate(link);
            for (int i = 0; i < 160; i++)
            {
                runtime.ApplySet(new LoggingSetRequest { Trace = LoggingToggle.On });
                for (int j = 0; j < 50; j++)
                    link.Record(0, new SyncEvent(SyncStage.Inbound, SyncOutcome.Unknown));
                runtime.ApplySet(new LoggingSetRequest { Trace = LoggingToggle.Off });
            }
            runtime.ApplySet(new LoggingSetRequest { Trace = LoggingToggle.On });
            link.Record(5, new SyncEvent(SyncStage.Result, SyncOutcome.Failed, Move: 17));
            runtime.Drain();
            var events = Read(fs, "trace");
            Assert.True(events.Length < 4000);
            Assert.Contains(events, item => item.GetProperty("session").GetUInt64() == 161
                && item.GetProperty("event").GetProperty("sync").GetProperty("move").GetInt32() == 17);
            int losses = events.Sum(item => item.GetProperty("event").TryGetProperty("gap", out var gap)
                ? gap.GetProperty("count").GetInt32() : 0);
            Assert.Equal(runtime.Observe().TraceDropCount, losses);
            Assert.Equal(8162, events.Count(item => item.GetProperty("event").TryGetProperty("sync", out _)) + losses);
            Assert.Contains(events, item => item.GetProperty("session").GetUInt64() == ulong.MaxValue);
        }

        [Fact]
        public void RotateAtLocalDayAndKeepUnrelatedFilesAndOtherChannel()
        {
            var fs = new MemoryLoggingFileSystem();
            var clock = new FakeLoggingClock(new DateTime(2026, 8, 21, 17, 0, 0, DateTimeKind.Utc));
            string root = Path.Combine(LoggingHarness.ContractRoot, "journal-v1");
            string old = Path.Combine(root, "daily.2026-08-01.2.1.jsonl");
            string large = Path.Combine(root, "daily.2026-08-20.3.1.jsonl.gz");
            string trace = Path.Combine(root, "trace.2026-08-20.3.1.jsonl.gz");
            string other = Path.Combine(root, "daily.other.log");
            foreach (string path in new[] { old, large, trace, other })
            {
                fs.TryWriteAllBytes(path, new byte[] { 1 });
                fs.SetLastWriteUtc(path, clock.UtcNow.AddDays(-1));
                fs.SetReportedLength(path, LoggingLimits.ClassTotalBytes);
            }
            fs.SetLastWriteUtc(old, clock.UtcNow.AddDays(-8));
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(true), fs, clock);
            var link = runtime.Offer();
            runtime.Activate(link);
            runtime.Drain();
            Assert.False(fs.FileExists(old));
            Assert.False(fs.FileExists(large));
            Assert.True(fs.FileExists(trace));
            Assert.True(fs.FileExists(other));
            string first = Assert.Single(fs.ListFiles(root), p => p.EndsWith(".jsonl"));
            clock.UtcNow = clock.UtcNow.AddDays(1);
            link.Record(1, new SyncEvent(SyncStage.Capture, SyncOutcome.Failed));
            runtime.Drain();
            Assert.True(fs.FileExists(first + ".gz"));
            Assert.Equal(1, Assert.Single(Read(fs, "daily")).GetProperty("frame").GetInt64());
        }
        [Fact]
        public void ShutdownCarriesFirstFailedBatchGapIntoRemainingRecords()
        {
            var fs = new MemoryLoggingFileSystem { FailNextAppends = 1 };
            using (var runtime = LoggingHarness.Start(LoggingHarness.Contract(true), fs))
            {
                var link = runtime.Offer();
                runtime.Activate(link);
                for (int i = 1; i <= 300; i++)
                    link.Record(i, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Sent));
            }
            string path = Assert.Single(fs.ListFiles(Path.Combine(LoggingHarness.ContractRoot, "journal-v1")));
            Assert.True(fs.TryReadAllBytes(path, out var bytes));
            using var compressed = new System.IO.Compression.GZipStream(new MemoryStream(bytes),
                System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(compressed);
            string[] lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var gap = JsonSerializer.Deserialize<JsonElement>(lines[0]).GetProperty("event").GetProperty("gap");
            Assert.Equal("storage", gap.GetProperty("reason").GetString());
            Assert.Equal(301, gap.GetProperty("count").GetInt32() + lines.Length - 2);
            Assert.Equal(300, JsonSerializer.Deserialize<JsonElement>(lines[^2]).GetProperty("frame").GetInt32());
            Assert.Equal("null", lines[^1]);
        }

        [Fact]
        public void DailyOnlyActivityExpiresOldTraceWithoutReservingAnotherVolume()
        {
            var fs = new MemoryLoggingFileSystem();
            var clock = new FakeLoggingClock(new DateTime(2026, 8, 21, 17, 0, 0, DateTimeKind.Utc));
            string root = Path.Combine(LoggingHarness.ContractRoot, "journal-v1");
            string old = Path.Combine(root, "trace.2026-08-10.1.1.jsonl.gz");
            string fresh = Path.Combine(root, "trace.2026-08-20.2.1.jsonl.gz");
            string other = Path.Combine(root, "trace.old.1.1.jsonl.gz");
            foreach (string path in new[] { old, fresh, other })
            {
                fs.TryWriteAllBytes(path, new byte[] { 1 });
                fs.SetLastWriteUtc(path, clock.UtcNow.AddDays(path == fresh ? -1 : -11));
            }
            fs.SetReportedLength(fresh, LoggingLimits.ClassTotalBytes);
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(true), fs, clock);
            var link = runtime.Offer();
            runtime.Activate(link);
            runtime.Drain();
            Assert.False(fs.FileExists(old));
            Assert.True(fs.FileExists(fresh));
            clock.UtcNow = clock.UtcNow.AddDays(7);
            link.Record(1, new SyncEvent(SyncStage.Capture, SyncOutcome.Ok));
            runtime.Drain();
            Assert.False(fs.FileExists(fresh));
            Assert.True(fs.FileExists(other));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void HealthOnlyRecoversAfterAffectedOperationSucceeds(bool journal)
        {
            var fs = new MemoryLoggingFileSystem();
            var clock = new FakeLoggingClock(DateTime.UtcNow);
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(true), fs, clock);
            var link = runtime.Offer();
            if (journal)
                runtime.Activate(link);
            void Write()
            {
                if (journal)
                    link.Record(1, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Sent));
                else
                    runtime.Write(new LoggingRecord { Stream = LoggingStreams.App, EventId = "WebView_hostConnected" });
                runtime.Drain();
            }
            Write();
            fs.FailGzip = journal;
            fs.FailListFiles = !journal;
            clock.UtcNow = clock.UtcNow.AddDays(1);
            Write();
            Assert.Equal(LoggingPersistenceHealth.Degraded, runtime.Observe().Persistence);
            fs.FailGzip = fs.FailListFiles = false;
            Write();
            Assert.Equal(LoggingFailureReason.WriterFault, runtime.Observe().Reason);
            clock.UtcNow = clock.UtcNow.AddDays(1);
            Write();
            Assert.Equal(LoggingPersistenceHealth.Healthy, runtime.Observe().Persistence);
        }
        [Fact]
        public void FailedBatchesKeepGapsFromDifferentTraceSessionsSeparate()
        {
            var fs = new MemoryLoggingFileSystem();
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(), fs);
            var link = runtime.Offer();
            runtime.Activate(link);
            fs.FailAppend = true;
            for (int i = 0; i < 2; i++)
            {
                runtime.ApplySet(new LoggingSetRequest { Trace = LoggingToggle.On });
                link.Record(i + 1, new SyncEvent(SyncStage.Capture, SyncOutcome.Failed));
                runtime.ApplySet(new LoggingSetRequest { Trace = LoggingToggle.Off });
            }
            runtime.Drain();
            Assert.Equal(4, runtime.Observe().TraceDropCount);
            Assert.Equal(LoggingFailureReason.WriterFault, runtime.Observe().Reason);
            fs.FailAppend = false;
            runtime.Drain();
            Assert.Equal(LoggingPersistenceHealth.Healthy, runtime.Observe().TraceHealth);
            var records = Read(fs, "trace");
            Assert.Equal(new[] { 1, 2 }, records.Select(item => item.GetProperty("session").GetInt32()));
            Assert.All(records, item => Assert.Equal(2, item.GetProperty("event").GetProperty("gap").GetProperty("count").GetInt32()));
            Assert.Empty(Read(fs, "daily"));
        }
    }
}
