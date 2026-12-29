using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using readboard;
using Xunit;

namespace Readboard.VerificationTests.Logging
{
    public sealed class LoggingHandshakeControllerTests
    {
        private const string RequestOne = "cmVxdWVzdDE";
        private const string RequestTwo = "cmVxdWVzdDI";

        [Fact]
        public void JournalRequiresCapabilityAndExactOfferOnThisConnection()
        {
            var fs = new MemoryLoggingFileSystem();
            var options = LoggingHarness.Contract(diagnostics: true);
            using var runtime = LoggingHarness.Start(options, fs);
            var sent = new List<string>();
            var handshake = new LoggingHandshakeController(options, runtime, sent.Add);
            string open = "readboardJournalOpen " + options.ProcessSessionId + " " + RequestOne;
            handshake.TryHandleInbound(open);
            Assert.Empty(sent);
            handshake.EmitCapability();
            handshake.TryHandleInbound(open.Replace(options.ProcessSessionId, "old"));
            Assert.Single(sent);
            Assert.True(handshake.TryHandleInbound(open));
            Assert.StartsWith("readboardJournalReady " + options.ProcessSessionId + " " + RequestOne + " ", sent[1]);
            string accept = sent[1].Replace("Ready", "Accept");
            handshake.TryHandleInbound(accept.Replace(RequestOne, RequestTwo));
            Assert.Null(handshake.Active);
            Assert.True(handshake.TryHandleInbound(accept));
            Assert.NotNull(handshake.Active);
            Assert.Equal(LoggingToggle.Off, runtime.Observe().Capture);
            handshake.Disconnect();
            handshake.EmitCapability();
            handshake.TryHandleInbound(open);
            Assert.NotEqual(sent[1], sent[3]);
            handshake.TryHandleInbound(accept);
            Assert.Null(handshake.Active);
        }
        [Fact]
        public void EmitCapability_AfterContractReady_UsesLiveObservedPersistence()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Contract(),
                    runtime,
                    sent.Add);

                handshake.EmitCapability();

                Assert.Single(sent);
                LoggingCapability capability;
                Assert.True(LoggingWireContract.TryParseCapability(sent[0], out capability));
                Assert.Equal(LoggingHarness.ProcessSessionId, capability.ProcessSessionId);
                Assert.Equal(LoggingToggle.Off, capability.Diagnostics);
                Assert.Equal(LoggingToggle.Off, capability.Capture);
                Assert.Equal(LoggingToggle.Off, capability.Trace);
                Assert.Equal(LoggingPersistenceHealth.Healthy, capability.Persistence);
                Assert.Equal(0, capability.DropCount);
            }
        }

        [Fact]
        public void EmitCapability_LegacyLaunch_SendsNothing()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Legacy(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Legacy(),
                    runtime,
                    sent.Add);

                handshake.EmitCapability();
                Assert.True(handshake.TryHandleInbound("readboardLoggingSet " + RequestOne + " on off off"));

                Assert.Empty(sent);
            }
        }

        [Fact]
        public void EmitCapability_UnavailablePath_StillSendsDeterminateToggles()
        {
            LaunchOptions options = LoggingHarness.Parse(
                LoggingHarness.ProcessSessionId,
                "--log-dir",
                "relative\\logs",
                "--host-session-id",
                LoggingHarness.HostSessionId,
                "--logging-contract",
                "1",
                "--diagnostics",
                "on",
                "--capture",
                "off");
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(options, fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    options,
                    runtime,
                    sent.Add);

                handshake.EmitCapability();

                Assert.Single(sent);
                LoggingCapability capability;
                Assert.True(LoggingWireContract.TryParseCapability(sent[0], out capability));
                Assert.Equal(LoggingToggle.On, capability.Diagnostics);
                Assert.Equal(LoggingToggle.Off, capability.Capture);
                Assert.Equal(LoggingToggle.Off, capability.Trace);
                Assert.Equal(LoggingPersistenceHealth.Unavailable, capability.Persistence);
                Assert.NotEqual(LoggingToggle.Unknown, capability.Diagnostics);
            }
        }

        [Fact]
        public void EmitCapability_ExistingButUnwritableRootReportsUnavailableBeforeFirstEvent()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem
            {
                FailWriteAllBytes = true
            };
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Contract(),
                    runtime,
                    sent.Add);

                handshake.EmitCapability();

                Assert.Single(sent);
                LoggingCapability capability;
                Assert.True(LoggingWireContract.TryParseCapability(sent[0], out capability));
                Assert.Equal(LoggingHarness.ContractRoot, runtime.LogRoot);
                Assert.Equal(LoggingPersistenceHealth.Unavailable, capability.Persistence);
                Assert.Equal(LoggingFailureReason.PathUnavailable, runtime.Observe().Reason);
                Assert.True(fileSystem.DirectoryExists(LoggingHarness.ContractRoot));
                Assert.False(fileSystem.HasPathPrefix(LoggingHarness.LocalAppData));

                Assert.True(handshake.TryHandleInbound(
                    "readboardLoggingSet " + RequestOne + " on off off"));
                Assert.Equal(2, sent.Count);
                LoggingObserved observed;
                Assert.True(LoggingWireContract.TryParseObserved(sent[1], out observed));
                Assert.Equal(LoggingToggle.On, observed.Diagnostics);
                Assert.Equal(LoggingPersistenceHealth.Unavailable, observed.Persistence);
                Assert.Equal(LoggingFailureReason.PathUnavailable, observed.Reason);
            }
        }

        [Fact]
        public void OpenWebViewDiagnosticsDirectory_ExistingButUnwritableRootDoesNotCreateOrOpen()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem
            {
                FailWriteAllBytes = true
            };
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> created = new List<string>();
                List<string> opened = new List<string>();

                bool openedDirectory = MainForm.TryOpenWebViewDiagnosticsDirectory(
                    runtime,
                    created.Add,
                    opened.Add);

                Assert.Equal(LoggingPersistenceHealth.Unavailable, runtime.Observe().Persistence);
                Assert.False(openedDirectory);
                Assert.Empty(created);
                Assert.Empty(opened);
            }
        }

        [Theory]
        [MemberData(nameof(DiagnosticsOpenFailureCases))]
        public void OpenWebViewDiagnosticsDirectory_CreateOrOpenFailure_ReturnsFalseWithoutThrowing(
            bool failCreate,
            Exception failure)
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> created = new List<string>();
                List<string> opened = new List<string>();

                bool openedDirectory = MainForm.TryOpenWebViewDiagnosticsDirectory(
                    runtime,
                    delegate(string path)
                    {
                        created.Add(path);
                        if (failCreate)
                            throw failure;
                    },
                    delegate(string path)
                    {
                        opened.Add(path);
                        if (!failCreate)
                            throw failure;
                    });

                Assert.False(openedDirectory);
                Assert.Single(created);
                Assert.Equal(runtime.CaptureDirectory, created[0]);
                if (failCreate)
                    Assert.Empty(opened);
                else
                {
                    Assert.Single(opened);
                    Assert.Equal(runtime.CaptureDirectory, opened[0]);
                }
            }
        }

        public static IEnumerable<object[]> DiagnosticsOpenFailureCases()
        {
            return new object[][]
            {
                new object[] { true, new IOException() },
                new object[] { true, new UnauthorizedAccessException() },
                new object[] { true, new Win32Exception() },
                new object[] { false, new IOException() },
                new object[] { false, new UnauthorizedAccessException() },
                new object[] { false, new Win32Exception() }
            };
        }

        [Fact]
        public void TryHandleInbound_AppliesTogglesIndependentlyAndAcknowledgesRequestId()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Contract(),
                    runtime,
                    sent.Add);

                Assert.True(handshake.TryHandleInbound("readboardLoggingSet " + RequestOne + " on off off"));
                Assert.True(handshake.TryHandleInbound("readboardLoggingSet " + RequestTwo + " off on off"));

                Assert.Equal(2, sent.Count);
                LoggingObserved first;
                LoggingObserved second;
                Assert.True(LoggingWireContract.TryParseObserved(sent[0], out first));
                Assert.True(LoggingWireContract.TryParseObserved(sent[1], out second));
                Assert.Equal(RequestOne, first.RequestId);
                Assert.Equal(LoggingToggle.On, first.Diagnostics);
                Assert.Equal(LoggingToggle.Off, first.Capture);
                Assert.Equal(LoggingToggle.Off, first.Trace);
                Assert.Equal(RequestTwo, second.RequestId);
                Assert.Equal(LoggingToggle.Off, second.Diagnostics);
                Assert.Equal(LoggingToggle.On, second.Capture);
                Assert.Equal(LoggingToggle.Off, second.Trace);
                Assert.Equal(LoggingHarness.ProcessSessionId, second.ProcessSessionId);
                Assert.Equal(LoggingToggle.On, runtime.Observe().Capture);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Diagnostics);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Trace);
            }
        }

        [Fact]
        public void TryHandleInbound_RepeatedSetIsIdempotent()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Contract(),
                    runtime,
                    sent.Add);
                string line = "readboardLoggingSet " + RequestOne + " off off on";

                Assert.True(handshake.TryHandleInbound(line));
                Assert.True(handshake.TryHandleInbound(line));

                LoggingObserved first;
                LoggingObserved second;
                Assert.True(LoggingWireContract.TryParseObserved(sent[0], out first));
                Assert.True(LoggingWireContract.TryParseObserved(sent[1], out second));
                Assert.Equal(first.Diagnostics, second.Diagnostics);
                Assert.Equal(first.Capture, second.Capture);
                Assert.Equal(first.Trace, second.Trace);
                Assert.Equal(LoggingToggle.On, runtime.Observe().Trace);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Capture);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Diagnostics);
            }
        }

        [Fact]
        public void TryHandleInbound_CaptureWriterFaultKeepsToggleOnAndDegradesOnlyPersistence()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Contract(),
                    runtime,
                    sent.Add);
                runtime.SetCaptureHealth(LoggingPersistenceHealth.Degraded);

                Assert.True(handshake.TryHandleInbound("readboardLoggingSet " + RequestOne + " off on off"));

                LoggingObserved observed;
                Assert.True(LoggingWireContract.TryParseObserved(sent[0], out observed));
                Assert.Equal(LoggingToggle.Off, observed.Diagnostics);
                Assert.Equal(LoggingToggle.On, observed.Capture);
                Assert.Equal(LoggingToggle.Off, observed.Trace);
                Assert.Equal(LoggingPersistenceHealth.Degraded, observed.Persistence);
                Assert.Equal(LoggingFailureReason.WriterFault, observed.Reason);
                Assert.Equal(0, observed.DropCount);
                Assert.Equal(LoggingToggle.On, runtime.Observe().Capture);
            }
        }

        [Fact]
        public void TryHandleInbound_MalformedControlLineDoesNotChangeToggles()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                List<string> sent = new List<string>();
                LoggingHandshakeController handshake = new LoggingHandshakeController(
                    LoggingHarness.Contract(),
                    runtime,
                    sent.Add);

                Assert.True(handshake.TryHandleInbound("readboardLoggingSet not valid on off off"));
                Assert.False(handshake.TryHandleInbound("place 3 4"));

                Assert.Empty(sent);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Diagnostics);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Capture);
                Assert.Equal(LoggingToggle.Off, runtime.Observe().Trace);
            }
        }

        [Fact]
        public void ApplySet_DoesNotWriteDebugDiagnosticsEnabled()
        {
            MemoryLoggingFileSystem fileSystem = new MemoryLoggingFileSystem();
            using (LoggingRuntime runtime = LoggingHarness.Start(LoggingHarness.Contract(), fileSystem))
            {
                LoggingSetRequest request;
                Assert.True(LoggingWireContract.TryParseSet(
                    "readboardLoggingSet " + RequestOne + " on on on",
                    out request));
                LoggingObserved observed = runtime.ApplySet(request);

                Assert.Equal(LoggingToggle.On, observed.Diagnostics);
                Assert.Equal(LoggingToggle.On, observed.Capture);
                Assert.Equal(LoggingToggle.On, observed.Trace);
                Assert.Equal(LoggingToggle.On, runtime.Observe().Diagnostics);
                Assert.Equal(LoggingToggle.On, runtime.Observe().Capture);
                Assert.Equal(LoggingToggle.On, runtime.Observe().Trace);
            }
        }
    }
}
