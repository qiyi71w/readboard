using System;
using System.Collections.Generic;
using System.Threading;

namespace readboard
{
    internal sealed partial class SyncSessionCoordinator : ISyncSessionCoordinator
    {
        private const int PendingMoveWaitTimeoutMs = 250;
        internal const string YikeGeometryUnavailableFailureReason = "Yike geometry unavailable.";
        private const int DisposeStateDisposed = 1;

        private readonly IReadBoardTransport transport;
        private readonly IReadBoardProtocolAdapter protocolAdapter;
        private readonly TimeProvider timeProvider;
        private readonly object stateLock = new object();
        private readonly OutboundProtocolDispatcher outboundProtocolDispatcher;
        private readonly OutboundBoardSnapshotEmitter outboundBoardSnapshotEmitter;
        private readonly AutoResetEvent pendingMoveEvent = new AutoResetEvent(false);
        private readonly ManualResetEventSlim continuousSyncStoppedEvent = new ManualResetEventSlim(true);
        private readonly ManualResetEventSlim syncIdleEvent = new ManualResetEventSlim(true);
        private int disposeState;
        private int inboundProtocolGeneration;
        private volatile bool acceptingInboundProtocolMessages;
        private EventHandler transportDisconnectedHandler;
        private string syncPlatform = "generic";
        private FoxWindowContext foxWindowContext = FoxWindowContext.Unknown();
        private bool forceRebuildArmed;
        private int? lastCapturedFoxMoveNumber;
        private int? lastSentBoardFoxMoveNumber;
        private LastMoveSource lastSentBoardLastMoveSource;
        private string lastSentWindowContextSignature;
        private long snapshotCacheGeneration;
        private bool stableSnapshotConfirmed;
        private string lastSentPlayStateSignature;
        private AutoPlayColorMode? lastSentAutoPlayColorMode;
        private int autoPlayAuthorizationGeneration;
        private SessionState sessionState;
        private IProtocolCommandHost host;
        private LoggingHandshakeController loggingHandshake;
        private EventHandler<string> inboundHandler;
        private JournalConnection Journal => loggingHandshake?.Active;

        public SyncSessionCoordinator(IReadBoardTransport transport, IReadBoardProtocolAdapter protocolAdapter)
            : this(transport, protocolAdapter, TimeProvider.System)
        {
        }

        internal SyncSessionCoordinator(
            IReadBoardTransport transport,
            IReadBoardProtocolAdapter protocolAdapter,
            TimeProvider timeProvider)
        {
            if (transport == null)
                throw new ArgumentNullException("transport");
            if (protocolAdapter == null)
                throw new ArgumentNullException("protocolAdapter");
            if (timeProvider == null)
                throw new ArgumentNullException(nameof(timeProvider));

            this.transport = transport;
            this.protocolAdapter = protocolAdapter;
            this.timeProvider = timeProvider;
            outboundProtocolDispatcher = new OutboundProtocolDispatcher(transport, protocolAdapter);
            outboundBoardSnapshotEmitter = new OutboundBoardSnapshotEmitter(outboundProtocolDispatcher, protocolAdapter);
            sessionState = new SessionState();
        }

        public bool StartedSync
        {
            get { return GetLockedSessionState(s => s.StartedSync); }
        }

        public bool KeepSync
        {
            get { return GetLockedSessionState(s => s.KeepSync); }
        }

        public bool IsContinuousSyncing
        {
            get { return GetLockedSessionState(s => s.IsContinuousSyncing); }
        }

        public bool SyncBoth
        {
            get { return GetLockedSessionState(s => s.SyncBoth); }
        }

        public bool IsProtocolSessionActive
        {
            get { return acceptingInboundProtocolMessages && !outboundProtocolDispatcher.IsClosed; }
        }

        private T GetLockedSessionState<T>(Func<SessionState, T> selector)
        {
            lock (stateLock)
                return selector(sessionState);
        }

        public void AttachHost(IProtocolCommandHost host)
        {
            if (host == null)
                throw new ArgumentNullException("host");
            this.host = host;
        }

        public void AttachLoggingHandshake(LoggingHandshakeController handshake)
        {
            loggingHandshake = handshake;
        }

        public void BindSessionState(SessionState state)
        {
            if (state == null)
                throw new ArgumentNullException("state");

            lock (stateLock)
            {
                sessionState = state;
            }
            UpdateContinuousSyncStoppedEvent();
            UpdateSyncIdleEvent();
        }

        public void SetCapturedFoxMoveNumber(int? foxMoveNumber)
        {
            lock (stateLock)
            {
                lastCapturedFoxMoveNumber = foxMoveNumber;
            }
        }

        public void SetSyncPlatform(string platform)
        {
            lock (stateLock)
            {
                string normalizedPlatform = NormalizeSyncPlatform(platform);
                if (!string.Equals(syncPlatform, normalizedPlatform, StringComparison.Ordinal))
                {
                    syncPlatform = normalizedPlatform;
                    ResetSyncCachesCore();
                }
            }
        }

        public void SetFoxWindowContext(FoxWindowContext context)
        {
            lock (stateLock)
            {
                foxWindowContext = FoxWindowContext.CopyOf(context);
            }
        }

        public void SetYikeContext(YikeWindowContext context)
        {
            lock (stateLock)
            {
                runtimeState.LastCapturedYikeContext = YikeWindowContext.CopyOf(context);
            }
        }

        public void SetYikeGeometry(YikeBoardGeometry geometry)
        {
            lock (stateLock)
            {
                runtimeState.LastCapturedYikeGeometry = YikeBoardGeometry.CopyOf(geometry);
                if (runtimeState.LastCapturedYikeGeometry == null)
                {
                    runtimeState.CurrentBoardPixelWidth = 0;
                    runtimeState.CurrentBoardPixelHeight = 0;
                    return;
                }
                if (runtimeState.LastCapturedYikeGeometry.IsUsable)
                {
                    runtimeState.CurrentBoardPixelWidth = runtimeState.LastCapturedYikeGeometry.Bounds.Width;
                    runtimeState.CurrentBoardPixelHeight = runtimeState.LastCapturedYikeGeometry.Bounds.Height;
                }
            }
        }

        public void ArmForceRebuild()
        {
            lock (stateLock)
            {
                forceRebuildArmed = true;
            }
        }

        public void Start()
        {
            int startedGeneration = Interlocked.Increment(ref inboundProtocolGeneration);
            outboundProtocolDispatcher.Open();
            acceptingInboundProtocolMessages = true;
            inboundHandler = (_, line) => OnMessageReceived(startedGeneration, line);
            transport.MessageReceived += inboundHandler;
            transportDisconnectedHandler = (_, _) => OnTransportDisconnected(startedGeneration);
            transport.Disconnected += transportDisconnectedHandler;
            transport.Start();
        }

        public void Stop()
        {
            if (Volatile.Read(ref disposeState) == DisposeStateDisposed)
                return;

            StopCore(false);
        }

        private void StopCore(bool waitForWorkers)
        {
            CloseOutboundProtocol();
            acceptingInboundProtocolMessages = false;
            Interlocked.Increment(ref inboundProtocolGeneration);
            StopSyncSessionCore(waitForWorkers);
            transport.MessageReceived -= inboundHandler;
            inboundHandler = null;
            loggingHandshake?.Disconnect();
            transport.Disconnected -= transportDisconnectedHandler;
            transportDisconnectedHandler = null;
            CancelPendingMove();
            continuousSyncStoppedEvent.Set();
            syncIdleEvent.Set();
            transport.Stop();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposeState, DisposeStateDisposed) == DisposeStateDisposed)
                return;

            try
            {
                StopCore(true);
            }
            finally
            {
                DisposeRuntimeDependencies();
                DisposeWaitHandles();
            }
        }

        public void SetSyncBoth(bool enabled)
        {
            lock (stateLock)
            {
                sessionState.SyncBoth = enabled;
            }
        }

        public void BeginContinuousSync()
        {
            lock (stateLock)
            {
                sessionState.IsContinuousSyncing = true;
            }
            UpdateContinuousSyncStoppedEvent();
        }

        public void EndContinuousSync()
        {
            lock (stateLock)
            {
                sessionState.IsContinuousSyncing = false;
            }
            UpdateContinuousSyncStoppedEvent();
        }

        public void BeginKeepSync()
        {
            lock (stateLock)
            {
                loggingHandshake?.BeginHistorySession();
                sessionState.StartedSync = true;
                sessionState.KeepSync = true;
            }
            UpdateSyncIdleEvent();
        }

        public void EndKeepSync()
        {
            loggingHandshake?.EndHistorySession();
            bool shouldSignal = false;
            lock (stateLock)
            {
                sessionState.PendingMove.Cancel();
                shouldSignal = sessionState.PendingMove.HasCompletedResult;
                sessionState.StartedSync = false;
                sessionState.KeepSync = false;
                ResetSyncCachesCore();
            }
            if (shouldSignal)
                pendingMoveEvent.Set();
            UpdateSyncIdleEvent();
        }

        public bool WaitForContinuousSyncStop(int millisecondsTimeout)
        {
            return continuousSyncStoppedEvent.Wait(millisecondsTimeout);
        }

        public bool WaitForSyncIdle(int millisecondsTimeout)
        {
            return syncIdleEvent.Wait(millisecondsTimeout);
        }


        private bool TryQueuePendingMove(MoveRequest request, int boardPixelWidth, int boardWidth)
        {
            lock (stateLock)
            {
                if (!sessionState.KeepSync || !sessionState.SyncBoth || boardPixelWidth < boardWidth)
                    return false;
                if (!sessionState.PendingMove.TryQueue(request, timeProvider))
                    return false;
                pendingConnection = Journal;
                pendingId = pendingConnection?.NextMove() ?? 0;
                pendingStart = System.Diagnostics.Stopwatch.GetTimestamp();
                pendingConnection?.Record(0, new SyncEvent(SyncStage.Pending, SyncOutcome.Queued,
                    Move: pendingId, Verify: request.VerifyMove));
                return true;
            }
        }

        private bool TryTakePendingMove(out MoveRequest request)
        {
            bool taken;
            bool shouldSignal;
            lock (stateLock)
            {
                taken = sessionState.PendingMove.TryBeginPlacement(out request);
                shouldSignal = sessionState.PendingMove.HasCompletedResult;
            }
            if (shouldSignal)
                pendingMoveEvent.Set();
            return taken;
        }

        private void HandlePendingMovePlacementResult(bool success)
        {
            bool shouldSignal;
            lock (stateLock)
            {
                sessionState.PendingMove.CompletePlacement(success, sessionState.KeepSync);
                shouldSignal = sessionState.PendingMove.HasCompletedResult;
            }
            if (shouldSignal)
                pendingMoveEvent.Set();
        }

        private PlaceRequestExecutionResult WaitForPendingMoveResult()
        {
            while (true)
            {
                lock (stateLock)
                {
                    bool completed = sessionState.PendingMove.TryConsumeResult(
                        sessionState.KeepSync, out PlaceRequestExecutionResult result);
                    if (completed)
                    {
                        pendingConnection?.Record(0, new SyncEvent(SyncStage.Result,
                            !result.ShouldSendResponse ? SyncOutcome.Cancelled : result.Success ? SyncOutcome.Ok :
                            sessionState.PendingMove.TimedOut ? SyncOutcome.Timeout : SyncOutcome.Failed,
                            JournalConnection.Elapsed(pendingStart), pendingId));
                        pendingConnection = null;
                        return result;
                    }
                }
                pendingMoveEvent.WaitOne(PendingMoveWaitTimeoutMs);
            }
        }

        private void ResolvePendingMove(RecognizedSyncSample sample, int boardWidth)
        {
            bool shouldSignal;
            lock (stateLock)
            {
                var confirmation = sessionState.PendingMove.Observe(sample.Snapshot, boardWidth);
                if (confirmation.HasValue && pendingConnection == sample.Connection)
                    pendingConnection?.Record(sample.Number, new SyncEvent(SyncStage.Confirmation,
                        confirmation.Value, JournalConnection.Elapsed(pendingStart), pendingId));
                shouldSignal = sessionState.PendingMove.HasCompletedResult;
            }
            if (shouldSignal)
                pendingMoveEvent.Set();
        }

        private void CancelPendingMove()
        {
            bool shouldSignal;
            lock (stateLock)
            {
                sessionState.PendingMove.Cancel();
                shouldSignal = sessionState.PendingMove.HasCompletedResult;
            }
            if (shouldSignal)
                pendingMoveEvent.Set();
        }

        public void ResetSyncCaches()
        {
            ResetSyncCaches(true);
        }

        public void SendClear()
        {
            ResetSyncCaches();
            SendProtocolMessage(protocolAdapter.CreateClearMessage());
        }

        public void SendClearBoard()
        {
            ResetSyncCaches();
            SendProtocolMessage(protocolAdapter.CreateClearBoardMessage());
        }

        public void SendOverlayLine(string protocolLine)
        {
            protocolLine = ReserveOverlayProtocolLine(protocolLine);
            if (string.IsNullOrWhiteSpace(protocolLine))
                return;

            SendProtocolLine(protocolLine);
        }

        public void SendBoardSnapshot(BoardSnapshot snapshot)
        {
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                OutboundBoardSnapshotBatch batch = TryBuildOutboundBoardSnapshotBatch(snapshot);
                if (batch != null)
                    EmitRecordedBatch(batch, null);
            });
        }

        public void NotifyReady(bool playPonderEnabled)
        {
            SendProtocolMessage(protocolAdapter.CreateReadyMessage());
            SendPonderStatus(playPonderEnabled);
            if (loggingHandshake != null)
                loggingHandshake.EmitCapability();
        }

        public void SendPonderStatus(bool playPonderEnabled)
        {
            SendProtocolMessage(protocolAdapter.CreatePonderStatusMessage(playPonderEnabled));
        }

        public void SendVersion(string version)
        {
            SendProtocolMessage(protocolAdapter.CreateVersionMessage(version));
        }

        public bool SendReadboardUpdateReady(string tag, string absoluteZipPath)
        {
            return outboundProtocolDispatcher.TrySend(
                protocolAdapter.CreateReadboardUpdateReadyMessage(tag, absoluteZipPath));
        }

        public void SendSync()
        {
            SendProtocolMessage(protocolAdapter.CreateSyncMessage());
            if (IsYikeSyncPlatform())
            {
                SendYikeSyncStart();
            }
        }

        public void SendStopSync()
        {
            outboundProtocolDispatcher.ExecuteBatch(SendStopSyncWhileSynchronized);
        }

        private void SendStopSyncWhileSynchronized()
        {
            if (IsYikeSyncPlatform())
                outboundProtocolDispatcher.SendMessageWhileSynchronized(protocolAdapter.CreateYikeSyncStopMessage());
            outboundProtocolDispatcher.SendMessageWhileSynchronized(protocolAdapter.CreateStopSyncMessage());
            // The host revokes play authorization on stopsync, even when the UI remains enabled.
            ClearSentAutoPlayAuthorization();
        }

        public void SendYikeSyncStart()
        {
            SendProtocolMessage(protocolAdapter.CreateYikeSyncStartMessage());
        }

        public void SendYikeSyncStop()
        {
            SendProtocolMessage(protocolAdapter.CreateYikeSyncStopMessage());
        }

        public void SendBothSync(bool enabled)
        {
            SendProtocolMessage(protocolAdapter.CreateBothSyncMessage(enabled));
        }

        public void SendEndSync()
        {
            SendProtocolMessage(protocolAdapter.CreateEndSyncMessage());
        }

        public void SendForegroundFoxInBoard(bool enabled)
        {
            SendProtocolMessage(protocolAdapter.CreateForegroundFoxInBoardMessage(enabled));
        }

        public void SendStart(int boardWidth, int boardHeight, IntPtr windowHandle, bool includeWindowHandle)
        {
            SendProtocolMessage(protocolAdapter.CreateStartMessage(boardWidth, boardHeight, windowHandle, includeWindowHandle));
        }

        public void SendPlay(
            string color,
            AutoPlayColorMode colorMode,
            string time,
            string playouts,
            string firstPolicy,
            AutoPlayMoveMode moveMode = AutoPlayMoveMode.FirstCandidate)
        {
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                SendPlayAuthorizationWhileSynchronized(
                    color,
                    colorMode,
                    time,
                    playouts,
                    firstPolicy,
                    moveMode,
                    true,
                    null);
            });
        }

        private void SendPlayAuthorizationWhileSynchronized(
            string color,
            AutoPlayColorMode colorMode,
            string time,
            string playouts,
            string firstPolicy,
            AutoPlayMoveMode moveMode,
            bool force,
            int? expectedGeneration)
        {
            string signature;
            lock (stateLock)
            {
                if (expectedGeneration.HasValue
                    && expectedGeneration.Value != autoPlayAuthorizationGeneration)
                    return;
                signature = BuildPlayStateSignatureForCurrentContext(
                    color,
                    time,
                    playouts,
                    firstPolicy,
                    moveMode);
                if (!force
                    && lastSentAutoPlayColorMode == AppConfig.NormalizeAutoPlayColorMode(colorMode)
                    && string.Equals(lastSentPlayStateSignature, signature, StringComparison.Ordinal))
                    return;
            }

            SendPlayAndRearmBoardSnapshotForGmaWhileSynchronized(
                protocolAdapter.CreatePlayMessage(color, time, playouts, firstPolicy, moveMode),
                moveMode);
            Journal?.Record(0, new SyncEvent(SyncStage.Authorization, SyncOutcome.Enabled, Path: (int)colorMode));
            LoggingRuntime logging = Program.CurrentContext == null ? null : Program.CurrentContext.Logging;
            if (logging != null && logging.Observe().Diagnostics == LoggingToggle.On)
            {
                logging.Write(new LoggingRecord
                {
                    Level = Microsoft.Extensions.Logging.LogLevel.Information,
                    Stream = LoggingStreams.App,
                    EventId = "fox.autoplay.play-dispatched",
                    Module = "SyncSessionCoordinator",
                    DiagnosticOnly = true,
                    Fields = new Dictionary<string, LoggingField>
                    {
                        ["color"] = LoggingField.Safe(color),
                        ["colorMode"] = LoggingField.Safe(colorMode),
                        ["moveMode"] = LoggingField.Safe(moveMode)
                    }
                });
            }
            lock (stateLock)
            {
                autoPlayAuthorizationGeneration++;
                lastSentPlayStateSignature = signature;
                lastSentAutoPlayColorMode = AppConfig.NormalizeAutoPlayColorMode(colorMode);
            }
        }

        private void SendPlayAndRearmBoardSnapshotForGmaWhileSynchronized(
            ProtocolMessage message,
            AutoPlayMoveMode moveMode)
        {
            outboundProtocolDispatcher.SendMessageWhileSynchronized(message);
            if (AppConfig.NormalizeAutoPlayMoveMode(moveMode) != AutoPlayMoveMode.GenmoveAnalyze)
                return;

            lock (stateLock)
            {
                sessionState.LastBoardPayload = null;
            }
        }

        public void SendNoInBoard()
        {
            SendProtocolMessage(protocolAdapter.CreateNoInBoardMessage());
        }

        public void SendNotInBoard()
        {
            SendProtocolMessage(protocolAdapter.CreateNotInBoardMessage());
        }

        public void SendPlacementResult(bool success)
        {
            SendProtocolMessage(protocolAdapter.CreatePlacementResultMessage(success));
        }

        public void SendTimeChanged(string numericValue)
        {
            SendProtocolMessage(protocolAdapter.CreateTimeChangedMessage(numericValue));
        }

        public void SendPlayoutsChanged(string numericValue)
        {
            SendProtocolMessage(protocolAdapter.CreatePlayoutsChangedMessage(numericValue));
        }

        public void SendFirstPolicyChanged(string numericValue)
        {
            SendProtocolMessage(protocolAdapter.CreateFirstPolicyChangedMessage(numericValue));
        }

        public void SendNoPonder()
        {
            SendProtocolMessage(protocolAdapter.CreateNoPonderMessage());
        }

        public void SendResumePonder()
        {
            SendProtocolMessage(protocolAdapter.CreateResumePonderMessage());
        }

        public void SendStopAutoPlay()
        {
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                RevokeAutoPlayAuthorizationWhileSynchronized(null, true, false);
            });
        }

        public void RevokeAutoPlayIfAuthorized()
        {
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                RevokeAutoPlayAuthorizationWhileSynchronized(null, false, false);
            });
        }

        private void RevokeAutoPlayAuthorizationWhileSynchronized(
            int? expectedGeneration,
            bool force,
            bool foxAutoOnly)
        {
            bool authorizationWasSent;
            lock (stateLock)
            {
                if (expectedGeneration.HasValue
                    && expectedGeneration.Value != autoPlayAuthorizationGeneration)
                    return;
                if (foxAutoOnly
                    && lastSentAutoPlayColorMode != AutoPlayColorMode.FoxAuto)
                    return;
                authorizationWasSent = lastSentPlayStateSignature != null;
            }

            if (force || authorizationWasSent)
            {
                outboundProtocolDispatcher.SendMessageWhileSynchronized(
                    protocolAdapter.CreateStopAutoPlayMessage());
            }
            ClearSentAutoPlayAuthorization();
        }

        private void ClearSentAutoPlayAuthorization()
        {
            lock (stateLock)
            {
                if (lastSentPlayStateSignature != null)
                    Journal?.Record(0, new SyncEvent(SyncStage.Authorization, SyncOutcome.Disabled));
                autoPlayAuthorizationGeneration++;
                lastSentPlayStateSignature = null;
                lastSentAutoPlayColorMode = null;
            }
        }

        public void SendPass()
        {
            SendProtocolMessage(protocolAdapter.CreatePassMessage());
        }

        public void SendShutdownProtocol()
        {
            outboundProtocolDispatcher.SendShutdown(
                protocolAdapter.CreateStopSyncMessage(),
                protocolAdapter.CreateBothSyncMessage(false),
                protocolAdapter.CreateEndSyncMessage());
        }

        public void SendLine(string line)
        {
            SendProtocolLine(line);
        }

        public void SendError(string message)
        {
            outboundProtocolDispatcher.SendError(message);
        }

        private void OnTransportDisconnected(int startedGeneration)
        {
            if (startedGeneration != Volatile.Read(ref inboundProtocolGeneration)
                || !acceptingInboundProtocolMessages
                || Volatile.Read(ref disposeState) == DisposeStateDisposed)
                return;

            // Close the gates and cancel workers before any UI-thread shutdown can be delayed.
            Stop();
            int disconnectedGeneration = unchecked(startedGeneration + 1);
            IProtocolCommandHost currentHost = host;
            if (currentHost == null)
                return;
            currentHost.DispatchProtocolCommand(delegate
            {
                if (disconnectedGeneration != Volatile.Read(ref inboundProtocolGeneration)
                    || Volatile.Read(ref disposeState) == DisposeStateDisposed)
                    return;
                currentHost.HandleQuitRequest();
            });
        }

        private void OnMessageReceived(int receivedGeneration, string rawLine)
        {
            if (!acceptingInboundProtocolMessages || receivedGeneration != Volatile.Read(ref inboundProtocolGeneration))
                return;
            if (loggingHandshake != null && rawLine != null && rawLine.TrimStart().StartsWith("readboard", StringComparison.Ordinal))
            {
                bool handled = false;
                outboundProtocolDispatcher.ExecuteBatch(() =>
                {
                    if (receivedGeneration == Volatile.Read(ref inboundProtocolGeneration))
                        handled = loggingHandshake.TryHandleInbound(rawLine);
                });
                if (handled)
                    return;
            }
            ProtocolMessage message = protocolAdapter.ParseInbound(rawLine);
            IProtocolCommandHost currentHost = host;
            Action command = CreateDispatchCommand(currentHost, message);
            Journal?.Record(0, new SyncEvent(SyncStage.Inbound,
                command == null ? SyncOutcome.Unknown : SyncOutcome.Received, Path: (int?)message?.Kind ?? 0));
            if (command == null || currentHost == null)
                return;
            currentHost.DispatchProtocolCommand(delegate
            {
                if (!acceptingInboundProtocolMessages
                    || receivedGeneration != Volatile.Read(ref inboundProtocolGeneration))
                    return;
                command();
            });
        }

        private Action CreateDispatchCommand(IProtocolCommandHost currentHost, ProtocolMessage message)
        {
            if (currentHost == null || message == null)
                return null;

            switch (message.Kind)
            {
                case ProtocolMessageKind.PlaceMove:
                    return () => currentHost.HandlePlaceRequest(message.MoveRequest);
                case ProtocolMessageKind.YikeContext:
                    return () => currentHost.HandleYikeContext(new YikeWindowContext
                    {
                        RoomToken = message.YikeRoomToken,
                        MoveNumber = message.YikeMoveNumber
                    });
                case ProtocolMessageKind.YikeGeometry:
                    return () => currentHost.HandleYikeGeometry(YikeBoardGeometry.CopyOf(message.YikeGeometry));
                case ProtocolMessageKind.YikeBrowserSyncStop:
                    return () =>
                    {
                        if (IsYikeSyncPlatform())
                            StopSyncSession();
                    };
                case ProtocolMessageKind.AnalysisState:
                    IAnalysisStateProtocolHost analysisHost = currentHost as IAnalysisStateProtocolHost;
                    return analysisHost == null
                        ? null
                        : () => analysisHost.HandleAnalysisState(message.AnalysisRunning);
                case ProtocolMessageKind.LossFocus:
                    return currentHost.HandleLossFocus;
                case ProtocolMessageKind.StopInBoard:
                    return currentHost.HandleStopInBoardRequest;
                case ProtocolMessageKind.VersionRequest:
                    return currentHost.HandleVersionRequest;
                case ProtocolMessageKind.Quit:
                    return currentHost.HandleQuitRequest;
                case ProtocolMessageKind.ReadboardUpdateSupported:
                    return currentHost.HandleReadboardUpdateSupported;
                case ProtocolMessageKind.ReadboardUpdatePackageV2Supported:
                    return currentHost.HandleReadboardUpdatePackageV2Supported;
                case ProtocolMessageKind.ReadboardUpdateInstalling:
                    return currentHost.HandleReadboardUpdateInstalling;
                case ProtocolMessageKind.ReadboardUpdateCancelled:
                    return currentHost.HandleReadboardUpdateCancelled;
                case ProtocolMessageKind.ReadboardUpdateFailed:
                    return () => currentHost.HandleReadboardUpdateFailed(
                        message.RawText.Substring(ProtocolKeywords.ReadboardUpdateFailedPrefix.Length));
                default:
                    return null;
            }
        }


        private int? ResolveEffectiveFoxMoveNumber(int? foxMoveNumber)
        {
            if (foxMoveNumber.HasValue)
                return foxMoveNumber;

            lock (stateLock)
            {
                return lastCapturedFoxMoveNumber;
            }
        }

        private string ReserveOverlayProtocolLine(string protocolLine)
        {
            if (string.IsNullOrWhiteSpace(protocolLine))
                return null;

            lock (stateLock)
            {
                if (string.Equals(sessionState.LastOverlayProtocolLine, protocolLine, StringComparison.Ordinal))
                    return null;
                sessionState.LastOverlayProtocolLine = protocolLine;
                return protocolLine;
            }
        }

        private OutboundBoardSnapshotBatch TryBuildOutboundBoardSnapshotBatch(
            BoardSnapshot snapshot,
            RecognizedSyncSample sample = null)
        {
            if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.Payload))
                return null;

            IList<string> protocolLines = snapshot.ProtocolLines;
            if (protocolLines == null || protocolLines.Count == 0)
                return null;

            int? effectiveFoxMoveNumber = ResolveEffectiveFoxMoveNumber(snapshot.FoxMoveNumber);
            OutboundWindowContext outboundContext;
            lock (stateLock)
            {
                if (sample != null)
                {
                    if (sample.OutboundConsumed || sample.CacheGeneration != snapshotCacheGeneration)
                        return null;
                    sample.OutboundConsumed = true;
                }
                outboundContext = BuildOutboundWindowContextUnsafe();
                bool sameResult = string.Equals(sessionState.LastBoardPayload, snapshot.Payload, StringComparison.Ordinal)
                    && lastSentBoardFoxMoveNumber == effectiveFoxMoveNumber
                    && lastSentBoardLastMoveSource == snapshot.LastMoveSource
                    && string.Equals(lastSentWindowContextSignature, outboundContext.Signature, StringComparison.Ordinal);
                if (sameResult && !outboundContext.ShouldForceRebuild)
                {
                    if (sample == null || !sample.AllowConfirmation || stableSnapshotConfirmed)
                        return null;
                    stableSnapshotConfirmed = true;
                    sample.Stable = true;
                }
                else
                {
                    stableSnapshotConfirmed = false;
                }

                sessionState.LastBoardPayload = snapshot.Payload;
                lastSentBoardFoxMoveNumber = effectiveFoxMoveNumber;
                lastSentBoardLastMoveSource = snapshot.LastMoveSource;
                lastSentWindowContextSignature = outboundContext.Signature;
                if (outboundContext.ShouldForceRebuild)
                    forceRebuildArmed = false;
            }

            return new OutboundBoardSnapshotBatch(
                outboundContext == null ? null : outboundContext.Messages,
                outboundContext != null && outboundContext.ShouldForceRebuild,
                effectiveFoxMoveNumber,
                snapshot.LastMoveSource,
                protocolLines);
        }

        private void ResetSyncCachesCore(bool keepObservation = false)
        {
            snapshotCacheGeneration++;
            if (!keepObservation)
            {
                previousCells = null;
                previousConnection = null;
                latestFrame = 0;
            }
            stableSnapshotConfirmed = false;
            sessionState.LastBoardPayload = null;
            sessionState.LastOverlayProtocolLine = null;
            lastSentBoardFoxMoveNumber = null;
            lastSentBoardLastMoveSource = LastMoveSource.None;
            lastSentWindowContextSignature = null;
            runtimeState.LastCapturedYikeContext = null;
            runtimeState.LastSentYikeContextSignature = null;
        }

        private void ResetSyncCaches(bool notifyHost)
        {
            lock (stateLock)
            {
                ResetSyncCachesCore();
            }

            if (notifyHost)
                NotifySyncCachesReset();
        }

        private void NotifySyncCachesReset()
        {
            SyncSessionRuntimeDependencies runtime = runtimeDependencies;
            if (runtime == null || runtime.Host == null)
                return;
            long observationGeneration;
            lock (workerLock)
            {
                bool keepSyncActive = GetLockedSessionState(s => s.StartedSync);
                bool continuousSyncActive = GetLockedSessionState(s => s.IsContinuousSyncing);
                if (keepSyncActive && Volatile.Read(ref activeKeepObservationGeneration) != 0)
                    observationGeneration = Volatile.Read(ref activeKeepObservationGeneration);
                else if (continuousSyncActive && Volatile.Read(ref activeContinuousObservationGeneration) != 0)
                    observationGeneration = Volatile.Read(ref activeContinuousObservationGeneration);
                else
                {
                    observationGeneration = Volatile.Read(ref latestStopObservationGeneration);
                    if (observationGeneration == 0)
                        observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
                }
            }
            NotifySyncCachesReset(observationGeneration);
        }

        private void NotifySyncCachesReset(long observationGeneration)
        {
            SyncSessionRuntimeDependencies runtime = runtimeDependencies;
            if (runtime == null || runtime.Host == null)
                return;
            runtime.Host.OnSyncCachesReset(observationGeneration);
        }



        private void DisposeWaitHandles()
        {
            pendingMoveEvent.Dispose();
            continuousSyncStoppedEvent.Dispose();
            syncIdleEvent.Dispose();
            keepSyncStopRequestedEvent.Dispose();
        }

        private void DisposeRuntimeDependencies()
        {
            SyncSessionRuntimeDependencies runtime = runtimeDependencies;
            if (runtime == null || runtime.DebugDiagnostics == null)
                return;

            runtime.DebugDiagnostics.Dispose();
            runtime.DebugDiagnostics = null;
        }


        private void UpdateSyncIdleEvent()
        {
            bool isIdle;
            lock (stateLock)
            {
                isIdle = !sessionState.StartedSync && !sessionState.KeepSync;
            }

            if (isIdle)
            {
                syncIdleEvent.Set();
                return;
            }

            syncIdleEvent.Reset();
        }

        private void UpdateContinuousSyncStoppedEvent()
        {
            bool isStopped;
            lock (stateLock)
            {
                isStopped = !sessionState.IsContinuousSyncing;
            }

            if (isStopped)
            {
                continuousSyncStoppedEvent.Set();
                return;
            }

            continuousSyncStoppedEvent.Reset();
        }

        private void SendProtocolLine(string line)
        {
            outboundProtocolDispatcher.SendLegacyLine(line);
        }

        private void SendProtocolMessage(ProtocolMessage message)
        {
            outboundProtocolDispatcher.Send(message);
        }

        private void CloseOutboundProtocol()
        {
            outboundProtocolDispatcher.Close();
        }

        private OutboundWindowContext BuildOutboundWindowContextUnsafe()
        {
            List<ProtocolMessage> messages = new List<ProtocolMessage>();
            List<string> signatureParts = new List<string>();

            string normalizedPlatform = NormalizeSyncPlatform(syncPlatform);
            messages.Add(protocolAdapter.CreateSyncPlatformMessage(normalizedPlatform));
            signatureParts.Add("platform=" + normalizedPlatform);

            if (string.Equals(normalizedPlatform, ProtocolKeywords.Yike, StringComparison.Ordinal))
            {
                YikeWindowContext yikeContext = YikeWindowContext.CopyOf(runtimeState.LastCapturedYikeContext);
                string yikeSignature = yikeContext.ContextSignature;
                signatureParts.Add("yike=" + yikeSignature);

                if (!string.IsNullOrWhiteSpace(yikeContext.RoomToken))
                {
                    string roomToken = yikeContext.RoomToken.Trim();
                    messages.Add(protocolAdapter.CreateYikeRoomTokenMessage(roomToken));
                }

                if (yikeContext.MoveNumber.HasValue)
                    messages.Add(protocolAdapter.CreateYikeMoveNumberMessage(yikeContext.MoveNumber.Value));

                return new OutboundWindowContext(messages, string.Join("|", signatureParts), forceRebuildArmed);
            }

            FoxWindowContext context = FoxWindowContext.CopyOf(foxWindowContext);
            signatureParts.Add("kind=" + (int)context.Kind);

            if (context.Kind == FoxWindowKind.LiveRoom)
            {
                if (!string.IsNullOrWhiteSpace(context.RoomToken))
                {
                    string roomToken = context.RoomToken.Trim();
                    messages.Add(protocolAdapter.CreateRoomTokenMessage(roomToken));
                    signatureParts.Add("room=" + roomToken);
                }

                if (context.LiveTitleMove.HasValue)
                {
                    messages.Add(protocolAdapter.CreateLiveTitleMoveMessage(context.LiveTitleMove.Value));
                    signatureParts.Add("liveMove=" + context.LiveTitleMove.Value);
                }
            }
            else if (context.Kind == FoxWindowKind.RecordView)
            {
                if (context.RecordCurrentMove.HasValue)
                {
                    messages.Add(protocolAdapter.CreateRecordCurrentMoveMessage(context.RecordCurrentMove.Value));
                    signatureParts.Add("recordCurrent=" + context.RecordCurrentMove.Value);
                }

                if (context.RecordTotalMove.HasValue)
                {
                    messages.Add(protocolAdapter.CreateRecordTotalMoveMessage(context.RecordTotalMove.Value));
                    signatureParts.Add("recordTotal=" + context.RecordTotalMove.Value);
                }

                messages.Add(protocolAdapter.CreateRecordAtEndMessage(context.RecordAtEnd));
                signatureParts.Add("recordAtEnd=" + (context.RecordAtEnd ? "1" : "0"));

                if (!string.IsNullOrWhiteSpace(context.TitleFingerprint))
                {
                    string fingerprint = context.TitleFingerprint.Trim();
                    messages.Add(protocolAdapter.CreateRecordTitleFingerprintMessage(fingerprint));
                    signatureParts.Add("fingerprint=" + fingerprint);
                }
            }

            return new OutboundWindowContext(messages, string.Join("|", signatureParts), forceRebuildArmed);
        }

        private string ResolveYikeContextSignatureUnsafe()
        {
            if (!string.Equals(NormalizeSyncPlatform(syncPlatform), ProtocolKeywords.Yike, StringComparison.Ordinal))
                return null;

            return (runtimeState.LastCapturedYikeContext ?? YikeWindowContext.Unknown()).ContextSignature;
        }

        private static string NormalizeSyncPlatform(string platform)
        {
            return string.IsNullOrWhiteSpace(platform) ? "generic" : platform.Trim().ToLowerInvariant();
        }

        private sealed class OutboundWindowContext
        {
            public OutboundWindowContext(IList<ProtocolMessage> messages, string signature, bool shouldForceRebuild)
            {
                Messages = messages;
                Signature = signature;
                ShouldForceRebuild = shouldForceRebuild;
            }

            public IList<ProtocolMessage> Messages { get; private set; }
            public string Signature { get; private set; }
            public bool ShouldForceRebuild { get; private set; }
        }
    }
}
