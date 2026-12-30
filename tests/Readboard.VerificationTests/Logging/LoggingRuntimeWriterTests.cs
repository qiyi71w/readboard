using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;
using Readboard.VerificationTests.Support;
using readboard;
using Xunit;

namespace Readboard.VerificationTests.Logging
{
    public sealed class LoggingRuntimeWriterTests
    {
        [Fact]
        public void LogsProjectInputsBeforeEnqueueAndDoNotAppendToOlderFiles()
        {
            var fs = new MemoryLoggingFileSystem();
            string path = Path.Combine(LoggingHarness.ContractRoot, "app.log");
            fs.TryWriteAllBytes(path, Encoding.UTF8.GetBytes("OLD_MARK"));
            LaunchOptions options = LoggingHarness.Contract(diagnostics: true);
            options.HostSessionId = "HOST_MARK";
            using var runtime = LoggingHarness.Start(options, fs);
            var input = new LoggingRecord
            {
                Level = LogLevel.Warning, EventId = "fox.autoplay.request", Module = "MODULE_MARK",
                CorrelationId = "ID_MARK", HostSessionId = "ID_MARK", ProcessSessionId = "PROCESS_MARK",
                Exception = new IOException("Cookie: PRIVATE_MARK\nplay>WIRE_MARK"),
                Fields = new System.Collections.Generic.Dictionary<string, LoggingField>()
                {
                    ["room"] = LoggingField.Tagged("ROOM_MARK", LoggingPrivacy.UserText),
                    ["reader"] = LoggingField.Safe("NICK_MARK"),
                    ["canSend"] = LoggingField.Safe(true)
                }
            };
            runtime.Write(input);
            input.Fields["canSend"].Value = "MUTATION_MARK";
            runtime.WriteSemantic(SemanticMessage.CreateLogWithDiagnostic("WARN", "KEY_MARK", "DETAIL_MARK", "ARG_MARK"), "ui");
            runtime.RecordCrash(input.Exception, "KIND_MARK");
            runtime.Drain();
            string app = fs.ReadAllText(path);
            string crash = fs.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "crash.log"));
            Assert.DoesNotContain("_MARK", app + crash);
            Assert.Contains("\"canSend\":{\"value\":true", app);
            Assert.Contains("fox.autoplay.request", crash);
            using var document = JsonDocument.Parse(crash);
            var failure = document.RootElement.GetProperty("fields").GetProperty("failure");
            Assert.Equal("io", failure.GetProperty("value").GetString());
            Assert.Contains(LoggingHarness.ProcessSessionId, crash);
        }
        [Fact]
        public void BoundedQueue_DropsLowPriorityWithoutBlockingProducer()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            fileSystem.BlockAppend = new ManualResetEventSlim(false);
            using var entered = new ManualResetEventSlim(false);
            fileSystem.AppendEntered = entered;
            using (LoggingRuntime runtime = LoggingHarness.Start(
                LoggingHarness.Contract(),
                fileSystem,
                startWorkers: true))
            {
                try
                {
                    runtime.Write(new LoggingRecord { EventId = "runtime.noise", Stream = LoggingStreams.App });
                    VerificationCompletion.Wait(entered, "Writer never entered the blocked append.");
                    for (int i = 0; i < LoggingLimits.QueueCapacity + 64; i++)
                    {
                        runtime.Write(new LoggingRecord
                        {
                            Level = LogLevel.Information,
                            EventId = "runtime.noise",
                            Stream = LoggingStreams.App
                        });
                    }

                    Assert.True(runtime.Observe().DropCount >= 32);
                    Assert.Equal(runtime.Observe().RuntimeDropCount, runtime.Observe().DropCount);
                    Assert.Equal(0, runtime.Observe().TraceDropCount);
                }
                finally
                {
                    fileSystem.AppendEntered = null;
                    fileSystem.BlockAppend.Set();
                }
            }
        }

        [Fact]
        public void BoundedQueue_EvictsLowPriorityToAdmitWarning()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                for (int i = 0; i < LoggingLimits.QueueCapacity; i++)
                {
                    runtime.Write(new LoggingRecord
                    {
                        Level = LogLevel.Information,
                        EventId = "runtime.noise",
                        Stream = LoggingStreams.App
                    });
                }
                runtime.Write(new LoggingRecord
                {
                    Level = LogLevel.Warning,
                    EventId = "fox.autoplay.request",
                    Stream = LoggingStreams.App
                });

                Assert.Equal(1, runtime.Observe().DropCount);
                runtime.Drain();
                string text = fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "app.log"));
                Assert.Contains("fox.autoplay.request", text);
            }
        }

        [Fact]
        public void FatalCrashKeepsFixedTailBeforeTermination()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            bool terminated = false;
            using (LoggingRuntime runtime = LoggingHarness.Start(
                LoggingHarness.Contract(),
                fileSystem,
                terminate: delegate { terminated = true; }))
            {
                for (int i = 0; i < 300; i++)
                {
                    runtime.Write(new LoggingRecord
                    {
                        Level = LogLevel.Information,
                        EventId = i == 0 ? "WebView_hostConnected" : "WebView_boardSent",
                        Stream = LoggingStreams.App
                    });
                }

                runtime.HandleUnhandledException(new InvalidOperationException("boom\nplay>secret-payload"), true);
                Assert.True(terminated);
                terminated = false;
                runtime.HandleUnobservedTaskException(new InvalidOperationException("background"));
                Assert.False(terminated);

                string crash = fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "crash.log"));
                Assert.Contains("runtime.unhandled", crash);
                Assert.Contains("\"stream\":\"crash\"", crash);
                Assert.Contains("invalid-operation", crash);
                Assert.DoesNotContain("secret-payload", crash);
                Assert.Contains("\"eventId\":\"WebView_boardSent\"", crash);
                Assert.DoesNotContain("\"eventId\":\"WebView_hostConnected\"", crash);
            }
        }

        [Fact]
        public void UnobservedTaskException_DoesNotTerminate()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            bool terminated = false;
            using (LoggingRuntime runtime = LoggingHarness.Start(
                LoggingHarness.Contract(),
                fileSystem,
                terminate: delegate { terminated = true; }))
            {
                runtime.HandleUnobservedTaskException(new InvalidOperationException("background"));
                runtime.Drain();
                Assert.False(terminated);
                Assert.Contains("unobserved", fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "crash.log")));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async System.Threading.Tasks.Task BlockedCrashSinkCannotHoldTermination(bool ui)
        {
            using var entered = new ManualResetEventSlim();
            using var terminated = new ManualResetEventSlim();
            using var released = new ManualResetEventSlim();
            var fs = new MemoryLoggingFileSystem { AppendEntered = entered, BlockAppend = released };
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(), fs, terminate: terminated.Set);
            var callback = System.Threading.Tasks.Task.Run(() =>
            {
                if (ui)
                    runtime.HandleThreadException(new IOException());
                else
                    runtime.HandleUnhandledException(new IOException(), true);
            });
            try
            {
                VerificationCompletion.Wait(entered, "Crash append did not start.");
                VerificationCompletion.Wait(terminated, "Termination was not requested while the sink was blocked.");
            }
            finally
            {
                released.Set();
                await VerificationCompletion.WaitAsync(callback, "Crash callback did not return.");
            }
        }

        [Theory]
        [InlineData("app")]
        [InlineData("trace")]
        public void PartialBatchCountsOnlyLostLinesAndRecoveryIsReadable(string stream)
        {
            var fs = new MemoryLoggingFileSystem();
            using var runtime = LoggingHarness.Start(LoggingHarness.Contract(true), fs);
            runtime.ApplySet(new LoggingSetRequest { Trace = LoggingToggle.On });
            void Put(string name) => runtime.Write(new LoggingRecord
            {
                Stream = stream, Level = LogLevel.Information, EventId = name
            });
            string path = Path.Combine(runtime.LogRoot, stream + ".log");
            Put("WebView_hostConnected");
            runtime.Drain();
            fs.PartialAppendBytes = (int)fs.GetLength(path) + 13;
            Put("WebView_hostConnected");
            Put("WebView_boardSent");
            Put("WebView_boardSent");
            runtime.Drain();
            Assert.Equal(2, runtime.Observe().DropCount);
            Assert.Equal(LoggingFailureReason.WriterFault, runtime.Observe().Reason);
            Put("WebView_hostReadyLog");
            runtime.Drain();
            Assert.Equal(LoggingPersistenceHealth.Healthy, runtime.Observe().Persistence);
            string[] lines = fs.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, lines.Length);
            Assert.Equal("WebView_hostReadyLog", System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(lines[2])
                .GetProperty("eventId").GetString());
        }

        [Fact]
        public void Rolling_ArchivesGzipAndEnforcesAgeAndClassCap()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            FakeLoggingClock clock = new FakeLoggingClock(new DateTime(2026, 8, 21, 17, 3, 0, DateTimeKind.Utc));
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem, clock))
            {
                string active = Path.Combine(LoggingHarness.ContractRoot, "app.log");
                string archive = Path.Combine(LoggingHarness.ContractRoot, "archive");
                runtime.Write(new LoggingRecord { Level = LogLevel.Information, EventId = "WebView_hostConnected", Stream = LoggingStreams.App });
                runtime.Drain();
                fileSystem.SetReportedLength(active, LoggingLimits.RollBytes);
                runtime.Write(new LoggingRecord { Level = LogLevel.Information, EventId = "WebView_hostReadyLog", Stream = LoggingStreams.App });
                runtime.Drain();

                string[] archives = new System.Collections.Generic.List<string>(fileSystem.ListFiles(archive)).ToArray();
                Assert.NotEmpty(archives);
                byte[] gzipBytes;
                Assert.True(fileSystem.TryReadAllBytes(archives[0], out gzipBytes));
                Assert.True(gzipBytes.Length >= 2);
                Assert.Equal(0x1f, gzipBytes[0]);
                Assert.Equal(0x8b, gzipBytes[1]);
                using (MemoryStream input = new MemoryStream(gzipBytes))
                using (GZipStream gzip = new GZipStream(input, CompressionMode.Decompress))
                using (MemoryStream output = new MemoryStream())
                {
                    gzip.CopyTo(output);
                    Assert.Contains("WebView_hostConnected", Encoding.UTF8.GetString(output.ToArray()));
                }
                Assert.Contains("WebView_hostReadyLog", fileSystem.ReadAllText(active));

                string oldArchive = Path.Combine(archive, "app.20260101T000000Z-1000000000.log.gz");
                Assert.True(fileSystem.TryWriteAllBytes(oldArchive, new byte[] { 1, 2, 3 }));
                fileSystem.SetLastWriteUtc(oldArchive, clock.UtcNow.AddDays(-8));
                fileSystem.SetReportedLength(oldArchive, 1024);

                string largeOne = Path.Combine(archive, "app.20260820T000000Z-1000000000.log.gz");
                string largeTwo = Path.Combine(archive, "app.20260820T010000Z-1000000000.log.gz");
                Assert.True(fileSystem.TryWriteAllBytes(largeOne, new byte[] { 4 }));
                Assert.True(fileSystem.TryWriteAllBytes(largeTwo, new byte[] { 5 }));
                fileSystem.SetLastWriteUtc(largeOne, clock.UtcNow.AddHours(-3));
                fileSystem.SetLastWriteUtc(largeTwo, clock.UtcNow.AddHours(-2));
                fileSystem.SetReportedLength(largeOne, 60L * 1024 * 1024);
                fileSystem.SetReportedLength(largeTwo, 60L * 1024 * 1024);

                fileSystem.SetReportedLength(active, LoggingLimits.RollBytes);
                runtime.Write(new LoggingRecord { Level = LogLevel.Information, EventId = "cleanup", Stream = LoggingStreams.App });
                runtime.Drain();

                Assert.False(fileSystem.FileExists(oldArchive));
                long remaining = 0;
                foreach (string path in fileSystem.ListFiles(archive))
                    remaining += fileSystem.GetLength(path);
                remaining += fileSystem.GetLength(active);
                Assert.True(remaining <= LoggingLimits.ClassTotalBytes);
            }
        }

        [Fact]
        public void Observed_AggregatesHealthAndIgnoresCaptureDrops()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(diagnostics: true), fileSystem))
            {
                LoggingObservedSnapshot healthy = runtime.Observe();
                Assert.Equal(LoggingToggle.On, healthy.Diagnostics);
                Assert.Equal(LoggingToggle.Off, healthy.Capture);
                Assert.Equal(LoggingToggle.Off, healthy.Trace);
                Assert.Equal(LoggingPersistenceHealth.Healthy, healthy.Persistence);
                Assert.Equal(LoggingFailureReason.Applied, healthy.Reason);
                Assert.False(fileSystem.DirectoryExists(Path.Combine(LoggingHarness.ContractRoot, "capture")));

                runtime.SetCaptureHealth(LoggingPersistenceHealth.Degraded);
                Assert.Equal(LoggingPersistenceHealth.Degraded, runtime.Observe().Persistence);
                runtime.SetCaptureHealth(LoggingPersistenceHealth.Unavailable);
                Assert.Equal(LoggingPersistenceHealth.Unavailable, runtime.Observe().Persistence);
                runtime.SetCaptureHealth(LoggingPersistenceHealth.Healthy);

                runtime.WriteDiagnostic(new LoggingRecord
                {
                    Level = LogLevel.Information,
                    EventId = "fox.autoplay.window",
                    Stream = LoggingStreams.App
                });
                runtime.Write(new LoggingRecord
                {
                    Level = LogLevel.Debug,
                    EventId = "trace.hidden",
                    Stream = LoggingStreams.Trace
                });
                runtime.Drain();
                string app = fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "app.log"));
                Assert.Contains("fox.autoplay.window", app);
                Assert.False(fileSystem.FileExists(Path.Combine(LoggingHarness.ContractRoot, "trace.log")));
            }
        }

        [Fact]
        public void DiagnosticsOff_StillWritesRuntimeAndCrashButNotDiagnosticEvents()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(diagnostics: false), fileSystem))
            {
                runtime.Write(new LoggingRecord
                {
                    Level = LogLevel.Information,
                    EventId = "WebView_hostConnected",
                    Stream = LoggingStreams.App
                });
                runtime.WriteDiagnostic(new LoggingRecord
                {
                    Level = LogLevel.Information,
                    EventId = "fox.autoplay.window",
                    Stream = LoggingStreams.App
                });
                runtime.RecordCrash(new InvalidOperationException("crash"), "unhandled");
                runtime.Drain();

                string app = fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "app.log"));
                Assert.Contains("WebView_hostConnected", app);
                Assert.DoesNotContain("fox.autoplay.window", app);
                Assert.Contains("runtime.unhandled", fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "crash.log")));
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Trace);
            }
        }

        [Fact]
        public void SemanticMessage_PersistsKeyAndDoesNotCreateCapture()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                runtime.WriteSemantic(
                    SemanticMessage.CreateLogWithDiagnostic("WARN", "WebView_hostReadyLog", "disk full", 20, 255),
                    "ui");
                runtime.Drain();
                string app = fileSystem.ReadAllText(Path.Combine(LoggingHarness.ContractRoot, "app.log"));
                Assert.Contains("\"key\":\"WebView_hostReadyLog\"", app);
                Assert.DoesNotContain("disk full", app);
                Assert.DoesNotContain("Enter an integer", app);
                Assert.False(fileSystem.DirectoryExists(Path.Combine(LoggingHarness.ContractRoot, "capture")));
            }
        }

        [Fact]
        public void WriterFault_DoesNotThrowToCaller()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                fileSystem.FailAppend = true;
                runtime.Write(new LoggingRecord
                {
                    Level = LogLevel.Error,
                    EventId = "runtime.fail",
                    Stream = LoggingStreams.App
                });
                runtime.Drain();
                LoggingObservedSnapshot snapshot = runtime.Observe();
                Assert.Equal(LoggingPersistenceHealth.Unavailable, snapshot.AppHealth);
                Assert.Equal(LoggingFailureReason.WriterFault, snapshot.Reason);
            }
        }

        [Fact]
        public void LegacyLaunch_ReportsLegacyReasonAndDoesNotRequireContractRoot()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Legacy(), fileSystem))
            {
                LoggingObservedSnapshot snapshot = runtime.Observe();
                Assert.Equal(LoggingFailureReason.LegacyHelper, snapshot.Reason);
                Assert.Equal(
                    Path.Combine(LoggingHarness.LocalAppData, "LizzieYzyNext", "ReadBoard", "logs"),
                    runtime.LogRoot);
                runtime.Write(new LoggingRecord
                {
                    Level = LogLevel.Information,
                    EventId = "WebView_hostConnected",
                    Stream = LoggingStreams.App
                });
                runtime.Drain();
                Assert.Contains(
                    "WebView_hostConnected",
                    fileSystem.ReadAllText(Path.Combine(runtime.LogRoot, "app.log")));
                Assert.False(fileSystem.HasPathPrefix(LoggingHarness.ContractRoot));
            }
        }

        [Fact]
        public void CleanupListFailure_MarksPersistenceDegraded()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            fileSystem.FailListFiles = true;
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                LoggingObservedSnapshot snapshot = runtime.Observe();
                Assert.Equal(LoggingPersistenceHealth.Degraded, snapshot.AppHealth);
                Assert.Equal(LoggingPersistenceHealth.Degraded, snapshot.Persistence);
                Assert.Equal(LoggingFailureReason.WriterFault, snapshot.Reason);
            }
        }
    }
}
