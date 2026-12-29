using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace readboard
{
    internal sealed partial class SyncSessionCoordinator
    {
        private const int ContinuousSyncPollIntervalMs = 100;

        private readonly object workerLock = new object();
        private readonly ManualResetEventSlim keepSyncStopRequestedEvent = new ManualResetEventSlim(true);
        private SyncSessionRuntimeDependencies runtimeDependencies;
        private readonly SyncSessionRuntimeState runtimeState = new SyncSessionRuntimeState();
        private Thread continuousSyncThread;
        private Thread keepSyncThread;
        private int syncLifecycleGeneration;
        private int nextContinuousSyncSessionId;
        private int activeContinuousSyncSessionId;
        private int nextKeepSyncSessionId;
        private int activeKeepSyncSessionId;
        private long activeContinuousObservationGeneration;
        private long activeKeepObservationGeneration;
        private long latestStopObservationGeneration;
        private int pendingKeepSyncStopCount;
        private int suppressDeferredStopSyncThroughSessionId;

        public void AttachRuntime(SyncSessionRuntimeDependencies runtimeDependencies)
        {
            if (runtimeDependencies == null)
                throw new ArgumentNullException("runtimeDependencies");
            if (runtimeDependencies.Host == null)
                throw new ArgumentNullException("runtimeDependencies.Host");
            if (runtimeDependencies.CaptureService == null)
                throw new ArgumentNullException("runtimeDependencies.CaptureService");
            if (runtimeDependencies.RecognitionService == null)
                throw new ArgumentNullException("runtimeDependencies.RecognitionService");
            if (runtimeDependencies.PlacementService == null)
                throw new ArgumentNullException("runtimeDependencies.PlacementService");
            if (runtimeDependencies.OverlayService == null)
                throw new ArgumentNullException("runtimeDependencies.OverlayService");

            runtimeDependencies.WindowLocator = runtimeDependencies.WindowLocator ?? new LegacySyncWindowLocator();
            runtimeDependencies.WindowDescriptorFactory = runtimeDependencies.WindowDescriptorFactory ?? new LegacyWindowDescriptorFactory();
            this.runtimeDependencies = runtimeDependencies;
        }

        public bool TryRunOneTimeSync()
        {
            SyncSessionRuntimeDependencies runtime = GetRuntimeDependencies();
            Volatile.Write(ref latestStopObservationGeneration, 0L);
            long observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
            bool yikeBrowserSyncStarted = false;
            if (IsYikeSyncPlatform() && IsProtocolSessionActive)
            {
                SendYikeSyncStart();
                yikeBrowserSyncStarted = true;
            }

            try
            {
                ResetRuntimeSyncCaches(runtime, observationGeneration);
                int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
                SyncCoordinatorHostSnapshot snapshot;
                if (!TryCaptureSnapshotOrRevoke(
                    runtime,
                    out snapshot,
                    autoPlayGeneration,
                    null))
                    return false;
                runtimeState.SelectedWindowHandle = snapshot.SelectedWindowHandle;
                runtimeState.ResetProbeState();
                if (!EnsureSyncSourceSelected(runtime, snapshot, true))
                {
                    DispatchAutoPlaySnapshotFailure(snapshot, autoPlayGeneration, null);
                    return false;
                }

                RecognizedSyncSample sample;
                if (!TryRecognizeSample(
                    runtime,
                    snapshot,
                    true,
                    out sample,
                    null,
                    observationGeneration))
                {
                    DispatchAutoPlaySnapshotFailure(snapshot, autoPlayGeneration, null);
                    runtime.Host.ShowRecognitionFailureMessage();
                    return false;
                }

                DispatchRecognizedSampleProtocol(
                    BuildRecognizedSampleProtocolDispatch(
                        snapshot,
                        sample,
                        true,
                        observationGeneration),
                    autoPlayGeneration,
                    null,
                    observationGeneration);
                return true;
            }
            finally
            {
                if (yikeBrowserSyncStarted)
                    SendYikeSyncStop();
            }
        }

        public bool TryStartKeepSync()
        {
            SyncSessionRuntimeDependencies runtime = GetRuntimeDependencies();
            if (StartedSync || IsContinuousSyncing)
                return false;
            int lifecycleGeneration = CaptureSyncLifecycleGeneration();
            int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
            Func<bool> isOperationCurrent = delegate
            {
                return IsKeepSyncStartCurrent(lifecycleGeneration, false);
            };

            SyncCoordinatorHostSnapshot snapshot;
            if (!TryCaptureSnapshotOrRevoke(
                runtime,
                out snapshot,
                autoPlayGeneration,
                isOperationCurrent))
                return false;
            if (!IsOperationCurrent(isOperationCurrent))
                return false;
            runtimeState.SelectedWindowHandle = snapshot.SelectedWindowHandle;
            return TryStartKeepSyncSession(runtime, snapshot, true, lifecycleGeneration, false);
        }

        public bool TryStartContinuousSync()
        {
            SyncSessionRuntimeDependencies runtime = GetRuntimeDependencies();
            if (StartedSync || IsContinuousSyncing)
                return false;
            int lifecycleGeneration = CaptureSyncLifecycleGeneration();
            int continuousSyncSessionId;

            if (!TryActivateContinuousSyncSession(runtime, lifecycleGeneration, out continuousSyncSessionId))
                return false;

            int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
            Func<bool> isOperationCurrent = delegate
            {
                return IsContinuousSyncWorkerCurrent(lifecycleGeneration, continuousSyncSessionId);
            };
            SyncCoordinatorHostSnapshot snapshot;
            if (TryCaptureSnapshotOrRevoke(
                    runtime,
                    out snapshot,
                    autoPlayGeneration,
                    isOperationCurrent)
                && IsOperationCurrent(isOperationCurrent)
                && snapshot.AutoMinimize)
                runtime.Host.MinimizeWindow();
            return true;
        }

        public void StopSyncSession()
        {
            lock (stateLock)
            {
                runtimeState.LastCapturedYikeGeometry = null;
            }
            StopSyncSessionCore(false);
        }

        public void StopSyncSessionAndClearBoard()
        {
            lock (stateLock)
            {
                runtimeState.LastCapturedYikeGeometry = null;
            }

            bool sendStopSync = StopSyncSessionCore(false, true);
            ResetSyncCaches();
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                if (sendStopSync)
                    SendStopSyncWhileSynchronized();
                outboundProtocolDispatcher.SendMessageWhileSynchronized(protocolAdapter.CreateClearBoardMessage());
            });
        }

        private void StopSyncSessionCore(bool waitForWorkers)
        {
            StopSyncSessionCore(waitForWorkers, false);
        }

        private bool StopSyncSessionCore(bool waitForWorkers, bool suppressDeferredStopSync)
        {
            Thread keepWorker;
            Thread continuousWorker;
            bool sendStopSync = false;

            lock (workerLock)
            {
                int keepSyncSessionId = Volatile.Read(ref activeKeepSyncSessionId);
                if (suppressDeferredStopSync)
                {
                    sendStopSync = keepSyncSessionId != 0 || pendingKeepSyncStopCount > 0;
                    if (sendStopSync)
                    {
                        suppressDeferredStopSyncThroughSessionId = Math.Max(
                            suppressDeferredStopSyncThroughSessionId,
                            nextKeepSyncSessionId);
                    }
                }
                Interlocked.Increment(ref syncLifecycleGeneration);
                EndContinuousSync();
                EndKeepSync();
                keepSyncStopRequestedEvent.Set();
                keepWorker = keepSyncThread;
                continuousWorker = continuousSyncThread;
            }

            CompleteWorkerStop(keepWorker, waitForWorkers);
            CompleteWorkerStop(continuousWorker, waitForWorkers);
            if (waitForWorkers)
            {
                CompleteStopCleanup();
                return sendStopSync;
            }

            CompleteStopCleanupIfIdle();
            return sendStopSync;
        }

        public PlaceRequestExecutionResult HandlePlaceRequest(MoveRequest request)
        {
            if (request == null)
                return PlaceRequestExecutionResult.NoResponse;

            SyncSessionRuntimeDependencies runtime = GetRuntimeDependencies();
            int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
            SyncCoordinatorHostSnapshot snapshot;
            if (!TryCaptureSnapshotOrRevoke(
                runtime,
                out snapshot,
                autoPlayGeneration,
                null))
                return PlaceRequestExecutionResult.NoResponse;
            int boardWidth = snapshot.BoardWidth;
            int boardPixelWidth = runtimeState.CurrentBoardPixelWidth;
            if (snapshot.SyncMode == SyncMode.Yike && !TryResolveYikePlacementBoardPixelWidth(out boardPixelWidth))
            {
                Journal?.Record(0, new SyncEvent(SyncStage.Pending, SyncOutcome.Skipped, Verify: request.VerifyMove));
                RecordPlacementSkipped(GetRuntimeDependencies(), snapshot, request, YikeGeometryUnavailableFailureReason);
                TrySendPlaceProtocolError(GetRuntimeDependencies(), YikeGeometryUnavailableFailureReason);
                return PlaceRequestExecutionResult.CreateResponse(false);
            }
            if (!TryQueuePendingMove(request, boardPixelWidth, boardWidth))
            {
                Journal?.Record(0, new SyncEvent(SyncStage.Pending, SyncOutcome.Rejected, Verify: request.VerifyMove));
                return PlaceRequestExecutionResult.NoResponse;
            }
            return WaitForPendingMoveResult();
        }

        private static void TrySendPlaceProtocolError(SyncSessionRuntimeDependencies runtime, string message)
        {
            if (runtime == null || runtime.Host == null || string.IsNullOrWhiteSpace(message))
                return;

            try
            {
                runtime.Host.TrySendPlaceProtocolError(message);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError(LoggingProjection.Failure(ex));
            }
        }

        private bool TryResolveYikePlacementBoardPixelWidth(out int boardPixelWidth)
        {
            boardPixelWidth = 0;
            YikeBoardGeometry geometry = runtimeState.LastCapturedYikeGeometry;
            if (geometry == null || !geometry.IsUsable)
                return false;
            boardPixelWidth = geometry.Bounds.Width;
            return true;
        }

        private bool TryActivateContinuousSyncSession(
            SyncSessionRuntimeDependencies runtime,
            int lifecycleGeneration,
            out int continuousSyncSessionId)
        {
            Thread worker;
            long observationGeneration;

            lock (workerLock)
            {
                if (!IsContinuousSyncStartCurrent(lifecycleGeneration))
                {
                    continuousSyncSessionId = 0;
                    return false;
                }

                observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
                BeginContinuousSync();
                continuousSyncSessionId = Interlocked.Increment(ref nextContinuousSyncSessionId);
                Volatile.Write(ref activeContinuousSyncSessionId, continuousSyncSessionId);
                Volatile.Write(ref latestStopObservationGeneration, 0L);
                Volatile.Write(ref activeContinuousObservationGeneration, observationGeneration);
                runtime.Host.OnContinuousSyncStarted(observationGeneration);
                worker = CreateContinuousSyncWorker(lifecycleGeneration, continuousSyncSessionId);
                continuousSyncThread = worker;
                worker.Start();
            }

            return true;
        }

        private void RunContinuousSyncLoop(int lifecycleGeneration, int continuousSyncSessionId)
        {
            SyncSessionRuntimeDependencies runtime = GetRuntimeDependencies();
            Func<bool> isOperationCurrent = delegate
            {
                return IsContinuousSyncWorkerCurrent(lifecycleGeneration, continuousSyncSessionId);
            };
            try
            {
                while (IsOperationCurrent(isOperationCurrent))
                {
                    if (!WaitForSyncIdle(ContinuousSyncPollIntervalMs))
                    {
                        if (!IsOperationCurrent(isOperationCurrent))
                            return;
                        continue;
                    }

                    int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
                    SyncCoordinatorHostSnapshot snapshot;
                    if (!TryCaptureSnapshotOrRevoke(
                        runtime,
                        out snapshot,
                        autoPlayGeneration,
                        isOperationCurrent))
                        return;
                    if (!IsOperationCurrent(isOperationCurrent))
                        return;
                    if (snapshot.ShowInBoard)
                        SendNoInBoard();
                    TryStartDiscoveredKeepSync(runtime, snapshot, lifecycleGeneration, continuousSyncSessionId);
                    if (!IsOperationCurrent(isOperationCurrent))
                        return;
                    if (WaitForContinuousSyncStop(ContinuousSyncPollIntervalMs))
                        return;
                }
            }
            finally
            {
                FinishContinuousSyncLoop(runtime, continuousSyncSessionId);
            }
        }

        private void FinishContinuousSyncLoop(
            SyncSessionRuntimeDependencies runtime,
            int continuousSyncSessionId)
        {
            bool notifyStop = false;
            long observationGeneration = 0;

            lock (workerLock)
            {
                if (continuousSyncThread != Thread.CurrentThread
                    || continuousSyncSessionId != Volatile.Read(ref activeContinuousSyncSessionId))
                    return;

                Volatile.Write(ref activeContinuousSyncSessionId, 0);
                observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
                Volatile.Write(ref latestStopObservationGeneration, observationGeneration);
                Volatile.Write(ref activeContinuousObservationGeneration, observationGeneration);
                if (StartedSync)
                    Volatile.Write(ref activeKeepObservationGeneration, observationGeneration);
                if (!StartedSync)
                    loggingHandshake?.History?.StopSession();
                continuousSyncThread = null;
                notifyStop = true;
            }

            if (notifyStop)
                runtime.Host.OnContinuousSyncStopped(observationGeneration);
        }

        private void TryStartDiscoveredKeepSync(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            int lifecycleGeneration,
            int continuousSyncSessionId)
        {
            int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
            Func<bool> isOperationCurrent = delegate
            {
                return IsContinuousSyncWorkerCurrent(lifecycleGeneration, continuousSyncSessionId)
                    && IsKeepSyncStartCurrent(lifecycleGeneration, true);
            };
            IntPtr handle = runtime.WindowLocator.FindWindowHandle(snapshot.SyncMode);
            if (handle == IntPtr.Zero)
            {
                DispatchAutoPlaySnapshotFailure(snapshot, autoPlayGeneration, isOperationCurrent);
                return;
            }
            long observationGeneration;
            lock (workerLock)
            {
                if (!IsOperationCurrent(isOperationCurrent))
                    return;
                observationGeneration = Volatile.Read(ref activeContinuousObservationGeneration);
                runtimeState.SelectedWindowHandle = handle;
            }
            runtime.Host.UpdateSelectedWindowHandle(handle, observationGeneration);
            SyncCoordinatorHostSnapshot refreshedSnapshot;
            if (!TryCaptureSnapshotOrRevoke(
                runtime,
                out refreshedSnapshot,
                autoPlayGeneration,
                isOperationCurrent))
                return;
            if (!IsOperationCurrent(isOperationCurrent))
                return;
            TryStartKeepSyncSession(runtime, refreshedSnapshot, false, lifecycleGeneration, true);
        }

        private bool TryStartKeepSyncSession(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            bool showMessages,
            int lifecycleGeneration,
            bool requireContinuousSync)
        {
            long observationGeneration;
            lock (workerLock)
            {
                if (!IsKeepSyncStartCurrent(lifecycleGeneration, requireContinuousSync))
                    return false;
                observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
                // Discovery retries belong to this same continuous lifecycle, including failed primes.
                if (requireContinuousSync)
                    Volatile.Write(ref activeContinuousObservationGeneration, observationGeneration);
                Volatile.Write(ref latestStopObservationGeneration, 0L);
            }
            runtimeState.ResetProbeState();
            Func<bool> isOperationCurrent = delegate
            {
                return IsSyncLifecycleCurrent(lifecycleGeneration);
            };
            int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
            if (!TrySendForegroundFoxState(snapshot, autoPlayGeneration, isOperationCurrent))
                return false;
            autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
            if (!TryPrimeSyncFrame(
                runtime,
                snapshot,
                showMessages,
                isOperationCurrent,
                observationGeneration))
            {
                DispatchAutoPlaySnapshotFailure(snapshot, autoPlayGeneration, isOperationCurrent);
                if (IsKeepSyncStartCurrent(lifecycleGeneration, requireContinuousSync))
                    HandleKeepSyncStartFailure(runtime, showMessages, observationGeneration);
                return false;
            }

            return TryActivateKeepSyncSession(
                runtime,
                snapshot,
                lifecycleGeneration,
                requireContinuousSync,
                observationGeneration);
        }

        private void HandleKeepSyncStartFailure(
            SyncSessionRuntimeDependencies runtime,
            bool restoreUi,
            long observationGeneration)
        {
            ResetRuntimeSyncCaches(runtime, observationGeneration);
            ClearRuntimeFrame(runtime, observationGeneration);
            runtimeState.ResetProbeState();
            CancelPendingMove();
            if (restoreUi)
                runtime.Host.OnKeepSyncStopped(false, observationGeneration);
        }

        private bool TryActivateKeepSyncSession(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            int lifecycleGeneration,
            bool requireContinuousSync,
            long observationGeneration)
        {
            Thread worker;

            lock (workerLock)
            {
                if (!IsKeepSyncStartCurrent(lifecycleGeneration, requireContinuousSync))
                    return false;

                int keepSyncSessionId = Interlocked.Increment(ref nextKeepSyncSessionId);
                Volatile.Write(ref activeKeepSyncSessionId, keepSyncSessionId);
                Volatile.Write(ref latestStopObservationGeneration, 0L);
                BeginKeepSync();
                Volatile.Write(ref activeKeepObservationGeneration, observationGeneration);
                runtime.Host.OnKeepSyncStarted(observationGeneration);
                ResetRuntimeSyncCaches(runtime, observationGeneration);
                keepSyncStopRequestedEvent.Reset();
                worker = CreateKeepSyncWorker(lifecycleGeneration, keepSyncSessionId);
                keepSyncThread = worker;
                if (!IsContinuousSyncing && snapshot.AutoMinimize)
                    runtime.Host.MinimizeWindow();
                worker.Start();
            }

            return true;
        }

        private void RunKeepSyncLoop(int lifecycleGeneration, int keepSyncSessionId)
        {
            bool firstSample = true;
            SyncSessionRuntimeDependencies runtime = GetRuntimeDependencies();
            Func<bool> isOperationCurrent = delegate
            {
                return IsKeepSyncWorkerCurrent(lifecycleGeneration, keepSyncSessionId);
            };
            try
            {
                bool shouldSendSync = false;
                lock (workerLock)
                {
                    if (!IsOperationCurrent(isOperationCurrent))
                        return;
                    shouldSendSync = true;
                }
                if (shouldSendSync)
                    SendSyncIfCurrent(isOperationCurrent);

                while (IsOperationCurrent(isOperationCurrent))
                {
                    int autoPlayGeneration = CaptureAutoPlayAuthorizationGeneration();
                    SyncCoordinatorHostSnapshot snapshot;
                    if (!TryCaptureSnapshotOrRevoke(
                        runtime,
                        out snapshot,
                        autoPlayGeneration,
                        isOperationCurrent))
                        return;
                    if (!IsOperationCurrent(isOperationCurrent))
                        return;
                    runtimeState.SelectedWindowHandle = ResolveSelectedWindowHandle(snapshot);
                    if (!EnsureSyncSourceSelected(runtime, snapshot, false))
                    {
                        DispatchAutoPlaySnapshotFailure(snapshot, autoPlayGeneration, isOperationCurrent);
                        return;
                    }
                    if (!IsOperationCurrent(isOperationCurrent))
                        return;
                    DispatchPendingMove(runtime, snapshot, isOperationCurrent);
                    if (!IsOperationCurrent(isOperationCurrent))
                        return;
                    if (!TryProcessKeepSyncSample(
                        runtime,
                        snapshot,
                        firstSample,
                        autoPlayGeneration,
                        isOperationCurrent,
                        Volatile.Read(ref activeKeepObservationGeneration)))
                    {
                        if (!IsOperationCurrent(isOperationCurrent))
                            return;
                        if (firstSample && snapshot.SyncMode != SyncMode.Yike)
                            return;
                    }
                    else
                    {
                        firstSample = false;
                    }
                    if (WaitForNextSample(snapshot.SampleIntervalMs))
                        return;
                }
            }
            finally
            {
                FinishKeepSyncLoop(runtime, keepSyncSessionId);
            }
        }

        private void FinishKeepSyncLoop(SyncSessionRuntimeDependencies runtime, int keepSyncSessionId)
        {
            bool notifyStop = false;
            bool shouldSendStopSync = false;
            bool continuousSyncActive = false;
            long observationGeneration = 0;

            lock (workerLock)
            {
                if (keepSyncThread != Thread.CurrentThread)
                    return;

                observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
                Volatile.Write(ref latestStopObservationGeneration, observationGeneration);
                Volatile.Write(ref activeKeepObservationGeneration, observationGeneration);
                Volatile.Write(ref activeKeepSyncSessionId, 0);
                EndKeepSync();
                keepSyncStopRequestedEvent.Set();
                ResetRuntimeSyncCaches(runtime, observationGeneration);
                shouldSendStopSync = true;
                pendingKeepSyncStopCount++;
                ClearRuntimeFrame(runtime, observationGeneration);
                keepSyncThread = null;
                continuousSyncActive = IsContinuousSyncing;
                if (continuousSyncActive)
                    Volatile.Write(ref activeContinuousObservationGeneration, observationGeneration);
                notifyStop = true;
            }

            if (shouldSendStopSync)
                SendDeferredStopSync(keepSyncSessionId);
            if (notifyStop)
                runtime.Host.OnKeepSyncStopped(continuousSyncActive, observationGeneration);
        }

        private void SendDeferredStopSync(int keepSyncSessionId)
        {
            bool pendingConsumed = false;
            try
            {
                outboundProtocolDispatcher.ExecuteBatch(delegate
                {
                    bool suppressed;
                    lock (workerLock)
                    {
                        if (pendingKeepSyncStopCount > 0)
                            pendingKeepSyncStopCount--;
                        pendingConsumed = true;
                        suppressed = keepSyncSessionId <= suppressDeferredStopSyncThroughSessionId;
                    }

                    if (suppressed)
                        return;
                    SendStopSyncWhileSynchronized();
                });
            }
            finally
            {
                if (!pendingConsumed)
                {
                    lock (workerLock)
                    {
                        if (pendingKeepSyncStopCount > 0)
                            pendingKeepSyncStopCount--;
                    }
                }
            }
        }

        private void SendSyncIfCurrent(Func<bool> isOperationCurrent)
        {
            bool startYikeSync = IsYikeSyncPlatform();
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                if (!IsOperationCurrent(isOperationCurrent))
                    return;
                outboundProtocolDispatcher.SendMessageWhileSynchronized(protocolAdapter.CreateSyncMessage());
                if (startYikeSync)
                    outboundProtocolDispatcher.SendMessageWhileSynchronized(protocolAdapter.CreateYikeSyncStartMessage());
            });
        }

        private bool TryProcessKeepSyncSample(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            bool firstSample,
            int autoPlayGeneration,
            Func<bool> isOperationCurrent,
            long observationGeneration)
        {
            RecognizedSyncSample sample;
            if (!TryRecognizeSample(
                runtime,
                snapshot,
                false,
                out sample,
                isOperationCurrent,
                observationGeneration))
            {
                DispatchAutoPlaySnapshotFailure(snapshot, autoPlayGeneration, isOperationCurrent);
                return false;
            }
            RecognizedSampleProtocolDispatch dispatch;
            lock (workerLock)
            {
                if (!IsOperationCurrent(isOperationCurrent))
                {
                    sample.Skip(SyncOutcome.Retired);
                    return false;
                }
                sample.AllowConfirmation = true;

                dispatch = BuildRecognizedSampleProtocolDispatch(
                    snapshot,
                    sample,
                    firstSample,
                    observationGeneration);
            }
            if (!IsOperationCurrent(isOperationCurrent))
            {
                dispatch.Sample?.Skip(SyncOutcome.Retired);
                return false;
            }
            DispatchRecognizedSampleProtocol(
                dispatch,
                autoPlayGeneration,
                isOperationCurrent,
                observationGeneration);
            return true;
        }

        private bool TryPrimeSyncFrame(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            bool showMessages,
            Func<bool> isOperationCurrent,
            long observationGeneration)
        {
            if (!IsOperationCurrent(isOperationCurrent))
                return false;
            runtimeState.SelectedWindowHandle = ResolveSelectedWindowHandle(snapshot);
            if (!EnsureSyncSourceSelected(runtime, snapshot, showMessages))
                return false;
            if (snapshot.SyncMode == SyncMode.Yike)
                return true;

            RecognizedSyncSample sample;
            if (!TryRecognizeSample(
                runtime,
                snapshot,
                true,
                out sample,
                isOperationCurrent,
                observationGeneration))
            {
                if (showMessages && IsOperationCurrent(isOperationCurrent))
                    runtime.Host.ShowRecognitionFailureMessage();
                return false;
            }
            if (sample.Snapshot == null || !sample.Snapshot.IsValid)
            {
                sample.Skip(SyncOutcome.Invalid);
                if (showMessages && IsOperationCurrent(isOperationCurrent))
                    runtime.Host.ShowRecognitionFailureMessage();
                return false;
            }
            if (!IsOperationCurrent(isOperationCurrent))
            {
                sample.Skip(SyncOutcome.Retired);
                return false;
            }
            sample.Skip(SyncOutcome.Prime);
            ResolvePendingMove(sample, snapshot.BoardWidth);
            return true;
        }

        private bool EnsureSyncSourceSelected(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            bool showMessages)
        {
            if (snapshot.SyncMode == SyncMode.Foreground)
                return EnsureSelectionBounds(snapshot, showMessages, runtime.Host);

            WindowDescriptor descriptor;
            IntPtr handle = ResolveSelectedWindowHandle(snapshot);
            if (handle == IntPtr.Zero || !runtime.WindowDescriptorFactory.TryCreate(handle, out descriptor))
            {
                if (snapshot.SyncMode == SyncMode.Background)
                    snapshot.BackgroundSelection?.Invalidate();
                if (showMessages)
                    runtime.Host.ShowMissingSyncSourceMessage();
                return false;
            }

            if (snapshot.SyncMode != SyncMode.Background)
                return true;
            PixelRect projectedSelection;
            if (snapshot.BackgroundSelection != null
                && snapshot.BackgroundSelection.TryProject(descriptor, out projectedSelection))
                return true;
            if (showMessages)
                runtime.Host.ShowMissingSyncSourceMessage();
            return false;
        }

        private static bool EnsureSelectionBounds(
            SyncCoordinatorHostSnapshot snapshot,
            bool showMessages,
            ISyncCoordinatorHost host)
        {
            PixelRect selection = snapshot.SelectionBounds;
            if (selection != null && selection.Width > 0 && selection.Height > 0)
                return true;
            if (showMessages)
                host.ShowMissingSyncSourceMessage();
            return false;
        }

        private bool TryRecognizeSample(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            bool allowBlackRetry,
            out RecognizedSyncSample sample,
            long observationGeneration)
        {
            return TryRecognizeSample(
                runtime,
                snapshot,
                allowBlackRetry,
                out sample,
                null,
                observationGeneration);
        }

        private bool TryRecognizeSample(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            bool allowBlackRetry,
            out RecognizedSyncSample sample,
            Func<bool> isOperationCurrent,
            long observationGeneration)
        {
            sample = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!IsOperationCurrent(isOperationCurrent))
                    return false;

                long cacheGeneration;
                lock (stateLock)
                    cacheGeneration = snapshotCacheGeneration;
                JournalConnection connection = Journal;
                long number = connection?.NextFrame() ?? 0;
                CaptureHistory history = loggingHandshake?.History;
                long permission = history?.Permission ?? 0;
                Stopwatch sampleStopwatch = Stopwatch.StartNew();
                BoardFrame frame = null;
                BoardRecognitionResult recognition;
                long stageStart = Stopwatch.GetTimestamp();
                try
                {
                    frame = CaptureFrame(runtime, snapshot, isOperationCurrent, out var captureFailure);
                    connection?.Record(number, new SyncEvent(SyncStage.Capture,
                        frame != null ? SyncOutcome.Ok : IsOperationCurrent(isOperationCurrent) ? SyncOutcome.Failed : SyncOutcome.Retired,
                        JournalConnection.Elapsed(stageStart), Path: (int)(frame?.CapturePath ?? CapturePathKind.Unknown),
                        Failure: (int)captureFailure));
                    stageStart = Stopwatch.GetTimestamp();
                    BoardRecognitionFailureKind failure = BoardRecognitionFailureKind.None;
                    recognition = frame == null ? null : RecognizeFrame(runtime, snapshot, frame, isOperationCurrent, out failure);
                    if (frame != null && recognition == null)
                        connection?.Record(number, new SyncEvent(SyncStage.Recognition,
                            IsOperationCurrent(isOperationCurrent) ? SyncOutcome.Failed : SyncOutcome.Retired,
                            JournalConnection.Elapsed(stageStart), Failure: (int)failure));
                }
                catch
                {
                    connection?.Record(number, new SyncEvent(frame == null ? SyncStage.Capture : SyncStage.Recognition,
                        SyncOutcome.Exception, JournalConnection.Elapsed(stageStart)));
                    throw;
                }
                long recognitionUs = connection == null ? 0 : JournalConnection.Elapsed(stageStart);
                if (recognition == null)
                    connection?.Record(number, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Skipped));
                if (recognition == null && runtime.FrameRecording == null && permission == 0)
                    return false;
                sampleStopwatch.Stop();

                lock (workerLock)
                {
                    if (!IsOperationCurrent(isOperationCurrent))
                    {
                        if (recognition != null)
                            connection?.Record(number, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Retired));
                        DisposeBoardFrame(frame);
                        return false;
                    }
                    lock (stateLock)
                    {
                        if (cacheGeneration != snapshotCacheGeneration)
                        {
                            if (recognition != null)
                                connection?.Record(number, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Retired));
                            DisposeBoardFrame(frame);
                            return false;
                        }
                        // A current failure is evidence; a retired attempt is not a capture gap.
                        runtime.FrameRecording?.TryRecord(frame, recognition?.Viewport, snapshot.BackgroundSelection?.RequestId);
                        if (recognition == null && permission != 0 && connection == Journal)
                            history.Capture(permission, number, frame, null, snapshot.BackgroundSelection?.RequestId, -1, true);
                    }
                    if (recognition == null)
                        return false;

                    sample = CompleteRecognizedSample(
                        runtime,
                        snapshot,
                        frame,
                        recognition,
                        sampleStopwatch.Elapsed,
                        observationGeneration,
                        connection, number, recognitionUs, cacheGeneration, history, permission);
                    sample.CacheGeneration = cacheGeneration;
                }
                if (!NeedsBlackRetry(sample, allowBlackRetry))
                    return true;
                sample.Skip(SyncOutcome.Retry);
            }
            return false;
        }

        private BoardFrame CaptureFrame(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            Func<bool> isOperationCurrent,
            out BoardCaptureFailureKind failure)
        {
            BoardCaptureResult captureResult = runtime.CaptureService.Capture(CreateCaptureRequest(runtime, snapshot));
            failure = captureResult?.FailureKind ?? BoardCaptureFailureKind.CaptureFailed;
            if (!IsOperationCurrent(isOperationCurrent))
            {
                if (captureResult != null && captureResult.Frame != null)
                    DisposeBoardFrame(captureResult.Frame);
                return null;
            }
            if (captureResult == null || !captureResult.Success || captureResult.Frame == null)
            {
                string failureReason = captureResult == null ? "Capture returned no result." : captureResult.FailureReason;
                RecordCaptureFailure(runtime, snapshot, captureResult, failureReason);
                SendError(failureReason);
                return null;
            }
            BoardFrame frame = NormalizeCapturedFrame(captureResult.Frame, snapshot);
            if (frame != null)
                frame.CapturePath = captureResult.CapturePath;
            return frame;
        }

        private BoardRecognitionResult RecognizeFrame(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            BoardFrame frame,
            Func<bool> isOperationCurrent,
            out BoardRecognitionFailureKind failure)
        {
            BoardRecognitionResult recognition = runtime.RecognitionService.Recognize(
                new BoardRecognitionRequest(snapshot.Thresholds) { Frame = frame });
            failure = recognition?.FailureKind ?? BoardRecognitionFailureKind.RecognitionFailed;
            if (!IsOperationCurrent(isOperationCurrent))
            {
                DisposeBoardFrame(frame);
                return null;
            }
            if (recognition == null || !recognition.Success || recognition.Snapshot == null)
            {
                string failureReason = recognition == null ? "Recognition returned no result." : recognition.FailureReason;
                RecordRecognitionFailure(runtime, snapshot, frame, failureReason);
                SendError(failureReason);
                DisposeBoardFrame(frame);
                return null;
            }
            return recognition;
        }

        private RecognizedSyncSample CompleteRecognizedSample(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            BoardFrame frame,
            BoardRecognitionResult recognition,
            TimeSpan duration,
            long observationGeneration,
            JournalConnection connection, long number, long recognitionUs, long cacheGeneration,
            CaptureHistory history, long permission)
        {
            int previousArea = runtimeState.CurrentBoardPixelWidth * runtimeState.CurrentBoardPixelHeight;
            ApplyRecognizedFrame(frame, recognition);
            RecordRecognitionSuccess(runtime, snapshot, frame, recognition.Snapshot);
            UpdateBoardGeometry(frame, snapshot);
            if (connection != null)
            {
                lock (stateLock)
                {
                    BoardSnapshot board = recognition.Snapshot;
                    int changes = -1;
                    if (cacheGeneration == snapshotCacheGeneration)
                    {
                        if (AreaChanged(previousArea))
                            previousCells = null;
                        changes = ObserveCells(connection, number, board);
                        if (permission != 0 && connection == Journal)
                            history.Capture(permission, number, frame, recognition.Viewport,
                                snapshot.BackgroundSelection?.RequestId, changes, !board.IsValid);
                    }
                    connection.Record(number, new SyncEvent(SyncStage.Recognition,
                        board.IsValid ? SyncOutcome.Ok : SyncOutcome.Invalid, recognitionUs,
                        Changes: changes, Source: board.LastMoveSource,
                        Cached: recognition.UsedCachedSnapshot, Black: board.BlackStoneCount, White: board.WhiteStoneCount));
                }
            }
            ReplaceRuntimeFrame(frame);
            runtimeState.InitialProbePending = false;
            IWebViewSyncCoordinatorHost webViewHost = runtime.Host as IWebViewSyncCoordinatorHost;
            if (webViewHost != null)
                webViewHost.OnBoardFrameRecognized(
                    frame,
                    runtimeState.CurrentBoardPixelWidth,
                    runtimeState.CurrentBoardPixelHeight,
                    runtime.PlacementService.CanResolvePlacementRegion(frame),
                    observationGeneration);
            runtime.Host.OnBoardSnapshotRecognized(
                recognition.Snapshot,
                duration,
                observationGeneration);
            return new RecognizedSyncSample(previousArea, frame, recognition.Snapshot)
            {
                Connection = connection,
                Number = number
            };
        }

        private static void RecordCaptureFailure(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            BoardCaptureResult captureResult,
            string failureReason)
        {
            if (runtime == null || runtime.DebugDiagnostics == null)
                return;

            runtime.DebugDiagnostics.RecordCaptureFailure(CreateDebugDiagnosticRecord(
                snapshot,
                captureResult == null ? null : captureResult.Frame,
                null,
                captureResult == null ? CapturePathKind.Unknown : captureResult.CapturePath,
                failureReason));
        }

        private static void RecordRecognitionFailure(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            BoardFrame frame,
            string failureReason)
        {
            if (runtime == null || runtime.DebugDiagnostics == null)
                return;

            runtime.DebugDiagnostics.RecordRecognitionFailure(CreateDebugDiagnosticRecord(
                snapshot,
                frame,
                null,
                ResolveCapturePath(frame),
                failureReason));
        }

        private static void RecordRecognitionSuccess(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            BoardFrame frame,
            BoardSnapshot boardSnapshot)
        {
            if (runtime == null || runtime.DebugDiagnostics == null)
                return;

            runtime.DebugDiagnostics.RecordRecognitionSuccess(CreateDebugDiagnosticRecord(
                snapshot,
                frame,
                boardSnapshot,
                ResolveCapturePath(frame),
                null));
        }

        private static BoardDebugDiagnosticRecord CreateDebugDiagnosticRecord(
            SyncCoordinatorHostSnapshot snapshot,
            BoardFrame frame,
            BoardSnapshot boardSnapshot,
            CapturePathKind capturePath,
            string failureReason)
        {
            return new BoardDebugDiagnosticRecord
            {
                SyncMode = snapshot == null ? SyncMode.Foreground : snapshot.SyncMode,
                BoardWidth = ResolveDebugBoardWidth(snapshot, frame),
                BoardHeight = ResolveDebugBoardHeight(snapshot, frame),
                CapturePath = capturePath,
                Frame = frame,
                Snapshot = boardSnapshot,
                FailureReason = failureReason
            };
        }

        private static CapturePathKind ResolveCapturePath(BoardFrame frame)
        {
            return frame == null ? CapturePathKind.Unknown : frame.CapturePath;
        }

        private static int ResolveDebugBoardWidth(SyncCoordinatorHostSnapshot snapshot, BoardFrame frame)
        {
            if (snapshot != null && snapshot.BoardWidth > 0)
                return snapshot.BoardWidth;
            if (frame != null && frame.BoardSize != null)
                return frame.BoardSize.Width;
            return 0;
        }

        private static int ResolveDebugBoardHeight(SyncCoordinatorHostSnapshot snapshot, BoardFrame frame)
        {
            if (snapshot != null && snapshot.BoardHeight > 0)
                return snapshot.BoardHeight;
            if (frame != null && frame.BoardSize != null)
                return frame.BoardSize.Height;
            return 0;
        }

        private bool NeedsBlackRetry(RecognizedSyncSample sample, bool allowBlackRetry)
        {
            if (!allowBlackRetry || sample.Snapshot == null || !sample.Snapshot.IsAllBlack)
                return false;
            runtimeState.PreferPrintWindow = false;
            if (runtimeState.RetriedAfterBlackFrame)
                return false;
            runtimeState.RetriedAfterBlackFrame = true;
            return true;
        }

        private BoardCaptureRequest CreateCaptureRequest(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot)
        {
            WindowDescriptor descriptor = null;
            if (snapshot.SyncMode != SyncMode.Foreground)
            {
                runtime.WindowDescriptorFactory.TryCreate(
                    ResolveSelectedWindowHandle(snapshot),
                    out descriptor);
            }
            return new BoardCaptureRequest
            {
                Window = descriptor,
                SyncMode = snapshot.SyncMode,
                BoardSize = new BoardDimensions(snapshot.BoardWidth, snapshot.BoardHeight),
                SelectionBounds = snapshot.SyncMode == SyncMode.Foreground ? snapshot.SelectionBounds : null,
                BackgroundSelection = snapshot.SyncMode == SyncMode.Background ? snapshot.BackgroundSelection : null,
                PreferPrintWindow = runtimeState.PreferPrintWindow,
                UseEnhancedCapture = snapshot.UseEnhancedCapture && runtimeState.PreferPrintWindow,
                IsInitialProbe = runtimeState.InitialProbePending && runtimeState.PreferPrintWindow
            };
        }


        private static BoardFrame NormalizeCapturedFrame(BoardFrame frame, SyncCoordinatorHostSnapshot snapshot)
        {
            if (frame == null || frame.Viewport == null || snapshot.SyncMode != SyncMode.Foreground || frame.Image == null)
                return frame;
            frame.Viewport.SourceBounds = new PixelRect(0, 0, frame.Image.Width, frame.Image.Height);
            frame.Viewport.CellWidth = frame.Image.Width / (double)snapshot.BoardWidth;
            frame.Viewport.CellHeight = frame.Image.Height / (double)snapshot.BoardHeight;
            return frame;
        }

        private static void ApplyRecognizedFrame(BoardFrame frame, BoardRecognitionResult recognition)
        {
            if (frame == null || recognition == null || recognition.Viewport == null)
                return;
            if (recognition.Viewport.ScreenBounds == null && frame.Viewport != null)
                recognition.Viewport.ScreenBounds = frame.Viewport.ScreenBounds;
            frame.Viewport = recognition.Viewport;
        }

        private void UpdateBoardGeometry(BoardFrame frame, SyncCoordinatorHostSnapshot snapshot)
        {
            PixelRect bounds = ResolveHostBounds(frame, snapshot.SyncMode);
            if (bounds == null)
                return;
            runtimeState.CurrentBoardPixelWidth = bounds.Width;
            runtimeState.CurrentBoardPixelHeight = bounds.Height;
        }

        private static PixelRect ResolveHostBounds(BoardFrame frame, SyncMode syncMode)
        {
            if (frame == null || frame.Viewport == null)
                return null;
            if (syncMode == SyncMode.Foreground)
                return frame.Viewport.ScreenBounds ?? frame.Viewport.SourceBounds;
            return frame.Viewport.SourceBounds ?? frame.Viewport.ScreenBounds;
        }

        private bool AreaChanged(int previousArea) => previousArea > 0 &&
            previousArea != runtimeState.CurrentBoardPixelWidth * runtimeState.CurrentBoardPixelHeight;

        private RecognizedSampleProtocolDispatch BuildRecognizedSampleProtocolDispatch(
            SyncCoordinatorHostSnapshot snapshot,
            RecognizedSyncSample sample,
            bool firstSample,
            long observationGeneration)
        {
            RecognizedSampleProtocolDispatch dispatch = new RecognizedSampleProtocolDispatch();
            dispatch.AutoPlaySnapshot = snapshot;
            dispatch.AllowAutoPlay = sample.Snapshot != null && sample.Snapshot.IsValid;
            if (!firstSample && AreaChanged(sample.PreviousArea))
            {
                // A resize resets outbound confirmation but the installed frame belongs to the new area.
                lock (stateLock)
                    ResetSyncCachesCore(keepObservation: true);
                NotifySyncCachesReset(observationGeneration);
                lock (stateLock)
                    sample.CacheGeneration = snapshotCacheGeneration;
                dispatch.ShouldSendClear = true;
            }
            dispatch.OverlayProtocolLine = ReserveOverlayProtocolLine(BuildOverlayProtocolLineIfNeeded(snapshot, sample.Frame));
            if (firstSample)
            {
                dispatch.StartMessage = protocolAdapter.CreateStartMessage(
                    snapshot.BoardWidth,
                    snapshot.BoardHeight,
                    ResolveSelectedWindowHandle(snapshot),
                    IncludeWindowHandle(snapshot.SyncMode));
            }
            ResolvePendingMove(sample, snapshot.BoardWidth);
            if (sample.Snapshot != null && sample.Snapshot.IsValid)
                dispatch.Sample = sample;
            else
                sample.Skip(SyncOutcome.Invalid);
            return dispatch;
        }

        private void DispatchRecognizedSampleProtocol(
            RecognizedSampleProtocolDispatch dispatch,
            int autoPlayGeneration,
            Func<bool> isOperationCurrent,
            long observationGeneration)
        {
            if (dispatch == null)
                return;

            bool boardSnapshotSent = false;
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                if (isOperationCurrent != null && !IsOperationCurrent(isOperationCurrent))
                {
                    dispatch.Sample?.Skip(SyncOutcome.Retired);
                    return;
                }
                lock (stateLock)
                {
                    if (dispatch.Sample != null && dispatch.Sample.CacheGeneration != snapshotCacheGeneration)
                    {
                        dispatch.Sample.Skip(SyncOutcome.Retired);
                        return;
                    }
                }
                if (dispatch.ShouldSendClear)
                    outboundProtocolDispatcher.SendMessageWhileSynchronized(protocolAdapter.CreateClearMessage());
                if (!string.IsNullOrWhiteSpace(dispatch.OverlayProtocolLine))
                    outboundProtocolDispatcher.SendLegacyLineWhileSynchronized(dispatch.OverlayProtocolLine);
                if (dispatch.StartMessage != null)
                    outboundProtocolDispatcher.SendMessageWhileSynchronized(dispatch.StartMessage);
                if (dispatch.Sample != null)
                {
                    OutboundBoardSnapshotBatch batch = TryBuildOutboundBoardSnapshotBatch(
                        dispatch.Sample.Snapshot, dispatch.Sample);
                    if (batch != null)
                    {
                        EmitRecordedBatch(batch, dispatch.Sample);
                        boardSnapshotSent = true;
                    }
                    else
                        dispatch.Sample.Skip(dispatch.Sample.OutboundConsumed ? SyncOutcome.Unchanged : SyncOutcome.Skipped);
                }
                ApplyAutoPlaySnapshotWhileSynchronized(
                    dispatch.AutoPlaySnapshot,
                    autoPlayGeneration,
                    dispatch.AllowAutoPlay);
            });
            if (boardSnapshotSent)
            {
                IWebViewSyncCoordinatorHost webViewHost = GetRuntimeDependencies().Host as IWebViewSyncCoordinatorHost;
                if (webViewHost != null)
                    webViewHost.OnBoardSnapshotSent(
                        dispatch.Sample.Snapshot,
                        observationGeneration);
            }
        }

        private string BuildOverlayProtocolLineIfNeeded(SyncCoordinatorHostSnapshot snapshot, BoardFrame frame)
        {
            if (!snapshot.ShowInBoard || snapshot.SyncMode == SyncMode.Foreground)
                return null;
            OverlayUpdateResult update = GetRuntimeDependencies().OverlayService.BuildUpdate(new OverlayUpdateRequest
            {
                Visibility = OverlayVisibility.Visible,
                Frame = frame,
                LegacyTypeToken = snapshot.LegacyTypeToken
            });
            return update == null || string.IsNullOrWhiteSpace(update.ProtocolLine)
                ? null
                : update.ProtocolLine;
        }

        private static bool IncludeWindowHandle(SyncMode syncMode)
        {
            return syncMode != SyncMode.Background && syncMode != SyncMode.Foreground;
        }

        private bool IsYikeSyncPlatform()
        {
            return string.Equals(
                NormalizeSyncPlatform(syncPlatform),
                ProtocolKeywords.Yike,
                StringComparison.Ordinal);
        }

        private void DispatchPendingMove(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            Func<bool> isOperationCurrent)
        {
            MoveRequest request;
            if (!TryTakePendingMove(out request))
                return;

            bool success = false;
            try
            {
                success = PlacePendingMove(runtime, snapshot, request, isOperationCurrent);
            }
            catch (Exception ex)
            {
                TryReportPendingMovePlacementException(runtime, ex, isOperationCurrent);
            }
            finally
            {
                HandlePendingMovePlacementResult(success);
            }
        }

        private void TryReportPendingMovePlacementException(
            SyncSessionRuntimeDependencies runtime,
            Exception exception,
            Func<bool> isOperationCurrent)
        {
            if (runtime == null || runtime.Host == null || exception == null)
                return;
            if (!IsOperationCurrent(isOperationCurrent))
                return;

            try
            {
                runtime.Host.TrySendPlaceProtocolError(exception.Message);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceError(LoggingProjection.Failure(ex));
            }
        }

        private bool PlacePendingMove(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            MoveRequest request,
            Func<bool> isOperationCurrent)
        {
            if (!IsOperationCurrent(isOperationCurrent))
                return false;

            BoardFrame placementFrame = ResolvePlacementFrame(snapshot);
            if (placementFrame == null)
            {
                pendingConnection?.Record(0, new SyncEvent(SyncStage.Attempt, SyncOutcome.Skipped, Move: pendingId,
                    Failure: (int)MovePlacementFailureKind.MissingFrame));
                if (snapshot != null && snapshot.SyncMode == SyncMode.Yike && IsOperationCurrent(isOperationCurrent))
                {
                    RecordPlacementSkipped(runtime, snapshot, request, YikeGeometryUnavailableFailureReason);
                    TrySendPlaceProtocolError(runtime, YikeGeometryUnavailableFailureReason);
                }
                return false;
            }

            long start = Stopwatch.GetTimestamp();
            long frame;
            lock (stateLock)
                frame = latestFrame;
            MovePlacementResult result;
            loggingHandshake?.History?.Placement();
            try
            {
                result = runtime.PlacementService.Place(new MovePlacementRequest
                {
                    Frame = placementFrame,
                    Move = new MoveRequest { X = request.X, Y = request.Y, VerifyMove = request.VerifyMove },
                    BringTargetToFront = snapshot.SyncMode == SyncMode.Foreground,
                    ShouldCancel = delegate { return !IsOperationCurrent(isOperationCurrent); }
                });
            }
            catch
            {
                pendingConnection?.Record(frame, new SyncEvent(SyncStage.Attempt, SyncOutcome.Exception,
                    JournalConnection.Elapsed(start), pendingId));
                throw;
            }
            pendingConnection?.Record(frame, new SyncEvent(SyncStage.Attempt,
                result?.Success == true ? SyncOutcome.Ok : SyncOutcome.Failed, JournalConnection.Elapsed(start), pendingId,
                Path: (int)(result?.PlacementPath ?? PlacementPathKind.Unknown),
                Failure: (int)(result?.FailureKind ?? MovePlacementFailureKind.PlacementFailed)));
            RecordPlacementResult(runtime, snapshot, placementFrame, result);
            if (result != null && result.Success)
            {
                return true;
            }
            if (!IsOperationCurrent(isOperationCurrent))
                return false;
            runtime.Host.TrySendPlaceProtocolError(result == null ? "Move placement returned no result." : result.FailureReason);
            return false;
        }

        private static void RecordPlacementSkipped(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            MoveRequest request,
            string failureReason)
        {
            if (runtime == null || runtime.DebugDiagnostics == null)
                return;

            BoardDebugDiagnosticRecord record = CreateDebugDiagnosticRecord(
                snapshot,
                null,
                null,
                CapturePathKind.Unknown,
                failureReason);
            if (request != null)
                record.PlacementCoordinate = new BoardCoordinate(request.X, request.Y);
            runtime.DebugDiagnostics.RecordPlacementSkipped(record);
        }

        private static void RecordPlacementResult(
            SyncSessionRuntimeDependencies runtime,
            SyncCoordinatorHostSnapshot snapshot,
            BoardFrame frame,
            MovePlacementResult result)
        {
            if (runtime == null || runtime.DebugDiagnostics == null)
                return;

            BoardDebugDiagnosticRecord record = CreateDebugDiagnosticRecord(
                snapshot,
                frame,
                null,
                ResolveCapturePath(frame),
                result == null ? "Move placement returned no result." : result.FailureReason);
            if (result != null)
            {
                record.PlacementCoordinate = result.Coordinate;
                record.PlacementPath = result.PlacementPath;
                record.PlacementTargetHandle = result.TargetHandle;
                record.PlacementClientX = result.ClientX;
                record.PlacementClientY = result.ClientY;
                record.PlacementMouseLParam = result.MouseLParam;
            }

            if (result != null && result.Success)
                runtime.DebugDiagnostics.RecordPlacementSuccess(record);
            else
                runtime.DebugDiagnostics.RecordPlacementFailure(record);
        }

        private BoardFrame ResolvePlacementFrame(SyncCoordinatorHostSnapshot snapshot)
        {
            BoardFrame frame = runtimeState.CurrentBoardFrame;
            if (snapshot == null || snapshot.SyncMode != SyncMode.Yike)
                return frame;

            YikeBoardGeometry geometry = runtimeState.LastCapturedYikeGeometry;
            if (geometry == null || !geometry.IsUsable)
                return null;

            return CreateYikePlacementFrame(frame, geometry, snapshot.SelectedWindowHandle);
        }

        private BoardFrame CreateYikePlacementFrame(BoardFrame currentFrame, YikeBoardGeometry geometry, IntPtr snapshotSelectedWindowHandle)
        {
            if (geometry == null || !geometry.IsUsable)
                return null;

            IntPtr selectedHandle = runtimeState.SelectedWindowHandle != IntPtr.Zero
                ? runtimeState.SelectedWindowHandle
                : snapshotSelectedWindowHandle;
            if (selectedHandle == IntPtr.Zero)
                return null;

            WindowDescriptor window = currentFrame == null ? null : currentFrame.Window;
            if (window == null)
            {
                window = new WindowDescriptor
                {
                    Handle = selectedHandle,
                    ClassName = "SunAwtFrame",
                    Bounds = CloneRect(geometry.Bounds),
                    IsDpiAware = true,
                    DpiScale = 1d,
                    IsJavaWindow = true
                };
            }
            else
            {
                window = CloneWindowDescriptor(window);
                window.Handle = selectedHandle;
                window.Bounds = CloneRect(geometry.Bounds);
                window.IsJavaWindow = true;
            }

            return new BoardFrame
            {
                Window = window,
                SyncMode = SyncMode.Yike,
                BoardSize = new BoardDimensions(geometry.BoardSize, geometry.BoardSize),
                Viewport = CreateYikeViewport(geometry)
            };
        }

        private static BoardViewport CreateYikeViewport(YikeBoardGeometry geometry)
        {
            BoardViewport viewport = new BoardViewport
            {
                SourceBounds = CloneRect(geometry.Bounds)
            };

            if (geometry.FirstIntersectionX.HasValue
                && geometry.FirstIntersectionY.HasValue
                && geometry.CellWidth > 0d
                && geometry.CellHeight > 0d)
            {
                viewport.FirstIntersectionX = geometry.FirstIntersectionX.Value;
                viewport.FirstIntersectionY = geometry.FirstIntersectionY.Value;
                viewport.CellWidth = geometry.CellWidth;
                viewport.CellHeight = geometry.CellHeight;
                return viewport;
            }

            viewport.CellWidth = geometry.Bounds.Width / (double)geometry.BoardSize;
            viewport.CellHeight = geometry.Bounds.Height / (double)geometry.BoardSize;
            return viewport;
        }

        private static WindowDescriptor CloneWindowDescriptor(WindowDescriptor window)
        {
            if (window == null)
                return null;

            return new WindowDescriptor
            {
                Handle = window.Handle,
                ClassName = window.ClassName,
                Title = window.Title,
                Bounds = CloneRect(window.Bounds),
                ClientBounds = CloneRect(window.ClientBounds),
                IsDpiAware = window.IsDpiAware,
                DpiScale = window.DpiScale,
                IsJavaWindow = window.IsJavaWindow
            };
        }

        private static PixelRect CloneRect(PixelRect rect)
        {
            return rect == null ? null : new PixelRect(rect.X, rect.Y, rect.Width, rect.Height);
        }

        private static bool IsUsableWindowBounds(PixelRect bounds)
        {
            return bounds != null && !bounds.IsEmpty;
        }

        private Thread CreateContinuousSyncWorker(int lifecycleGeneration, int continuousSyncSessionId)
        {
            Thread worker = new Thread(new ThreadStart(delegate
            {
                RunContinuousSyncLoop(lifecycleGeneration, continuousSyncSessionId);
            }));
            worker.IsBackground = true;
            worker.Name = "ReadboardContinuousSyncWorker";
            worker.SetApartmentState(ApartmentState.STA);
            return worker;
        }

        private Thread CreateKeepSyncWorker(int lifecycleGeneration, int keepSyncSessionId)
        {
            Thread worker = new Thread(new ThreadStart(delegate
            {
                RunKeepSyncLoop(lifecycleGeneration, keepSyncSessionId);
            }));
            worker.IsBackground = true;
            worker.Name = "ReadboardKeepSyncWorker";
            worker.SetApartmentState(ApartmentState.STA);
            return worker;
        }

        private void CompleteStopCleanup()
        {
            Volatile.Write(ref activeKeepSyncSessionId, 0);
            SyncSessionRuntimeDependencies runtime = runtimeDependencies;
            long observationGeneration = Volatile.Read(ref latestStopObservationGeneration);
            if (runtime != null && observationGeneration == 0)
            {
                observationGeneration = runtime.Host.AllocateSessionObservationGeneration();
                Volatile.Write(ref latestStopObservationGeneration, observationGeneration);
            }
            if (runtime != null)
            {
                ClearRuntimeFrame(runtime, observationGeneration);
                ResetRuntimeSyncCaches(runtime, observationGeneration);
            }
            runtimeState.ResetProbeState();
        }

        private void CompleteStopCleanupIfIdle()
        {
            lock (workerLock)
            {
                if (keepSyncThread != null)
                    return;
                CompleteStopCleanup();
            }
        }

        private static void CompleteWorkerStop(Thread worker, bool waitForWorker)
        {
            if (worker == null || worker == Thread.CurrentThread)
                return;
            worker.Join(waitForWorker ? Timeout.Infinite : 0);
        }

        private int CaptureSyncLifecycleGeneration()
        {
            return Volatile.Read(ref syncLifecycleGeneration);
        }

        private bool IsSyncLifecycleCurrent(int lifecycleGeneration)
        {
            return lifecycleGeneration == Volatile.Read(ref syncLifecycleGeneration);
        }

        private bool IsKeepSyncStartCurrent(int lifecycleGeneration, bool requireContinuousSync)
        {
            if (!IsSyncLifecycleCurrent(lifecycleGeneration) || StartedSync)
                return false;
            return requireContinuousSync ? IsContinuousSyncing : !IsContinuousSyncing;
        }

        private bool IsContinuousSyncStartCurrent(int lifecycleGeneration)
        {
            return IsSyncLifecycleCurrent(lifecycleGeneration)
                && !StartedSync
                && !IsContinuousSyncing;
        }

        private bool IsContinuousSyncWorkerCurrent(int lifecycleGeneration, int continuousSyncSessionId)
        {
            return IsSyncLifecycleCurrent(lifecycleGeneration)
                && continuousSyncSessionId == Volatile.Read(ref activeContinuousSyncSessionId)
                && IsContinuousSyncing;
        }

        private bool IsKeepSyncWorkerCurrent(int lifecycleGeneration, int keepSyncSessionId)
        {
            return IsSyncLifecycleCurrent(lifecycleGeneration)
                && keepSyncSessionId == Volatile.Read(ref activeKeepSyncSessionId)
                && StartedSync
                && KeepSync;
        }

        private static bool IsOperationCurrent(Func<bool> isOperationCurrent)
        {
            return isOperationCurrent == null || isOperationCurrent();
        }

        private bool WaitForNextSample(int sampleIntervalMs)
        {
            if (sampleIntervalMs <= 0)
            {
                Thread.Yield();
                return keepSyncStopRequestedEvent.Wait(0);
            }
            return keepSyncStopRequestedEvent.Wait(sampleIntervalMs);
        }

        private bool TrySendForegroundFoxState(
            SyncCoordinatorHostSnapshot snapshot,
            int autoPlayGeneration,
            Func<bool> isOperationCurrent)
        {
            bool sent = false;
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                if (!IsOperationCurrent(isOperationCurrent))
                    return;

                outboundProtocolDispatcher.SendMessageWhileSynchronized(
                    protocolAdapter.CreateForegroundFoxInBoardMessage(
                        snapshot.ShowInBoard && snapshot.SupportsForegroundFoxInBoardProtocol));
                ApplyAutoPlaySnapshotWhileSynchronized(snapshot, autoPlayGeneration, true);
                sent = true;
            });
            return sent;
        }

        private void DispatchAutoPlayRevocation(
            int autoPlayGeneration,
            Func<bool> isOperationCurrent,
            bool foxAutoOnly)
        {
            outboundProtocolDispatcher.ExecuteBatch(delegate
            {
                if (!IsOperationCurrent(isOperationCurrent))
                    return;
                RevokeAutoPlayAuthorizationWhileSynchronized(
                    autoPlayGeneration,
                    false,
                    foxAutoOnly);
            });
        }

        private void DispatchAutoPlaySnapshotFailure(
            SyncCoordinatorHostSnapshot snapshot,
            int autoPlayGeneration,
            Func<bool> isOperationCurrent)
        {
            if (snapshot == null
                || AppConfig.NormalizeAutoPlayColorMode(snapshot.AutoPlayColorMode)
                    != AutoPlayColorMode.FoxAuto)
                return;
            DispatchAutoPlayRevocation(autoPlayGeneration, isOperationCurrent, true);
        }

        private void ApplyAutoPlaySnapshotWhileSynchronized(
            SyncCoordinatorHostSnapshot snapshot,
            int autoPlayGeneration,
            bool allowPlay)
        {
            if (snapshot == null)
                return;
            AutoPlayColorMode colorMode = AppConfig.NormalizeAutoPlayColorMode(
                snapshot.AutoPlayColorMode);
            if (!SyncBoth
                || !allowPlay
                || string.IsNullOrWhiteSpace(snapshot.PlayColor))
            {
                if (colorMode == AutoPlayColorMode.FoxAuto)
                {
                    RevokeAutoPlayAuthorizationWhileSynchronized(
                        autoPlayGeneration,
                        false,
                        true);
                }
                return;
            }

            SendPlayAuthorizationWhileSynchronized(
                snapshot.PlayColor,
                colorMode,
                NormalizeNumericValue(snapshot.AiTimeValue),
                NormalizeNumericValue(snapshot.PlayoutsValue),
                NormalizeNumericValue(snapshot.FirstPolicyValue),
                AppConfig.NormalizeAutoPlayMoveMode(snapshot.AutoPlayMoveMode),
                false,
                autoPlayGeneration);
        }

        private int CaptureAutoPlayAuthorizationGeneration()
        {
            lock (stateLock)
                return autoPlayAuthorizationGeneration;
        }

        private string BuildPlayStateSignatureForCurrentContext(
            string color,
            string time,
            string playouts,
            string firstPolicy,
            AutoPlayMoveMode moveMode)
        {
            return BuildPlayStateSignature(
                color,
                NormalizeNumericValue(time),
                NormalizeNumericValue(playouts),
                NormalizeNumericValue(firstPolicy),
                AppConfig.NormalizeAutoPlayMoveMode(moveMode),
                BuildPlayRearmContextSignatureUnsafe());
        }

        private string BuildPlayRearmContextSignatureUnsafe()
        {
            string normalizedPlatform = NormalizeSyncPlatform(syncPlatform);
            if (string.Equals(normalizedPlatform, ProtocolKeywords.Yike, StringComparison.Ordinal))
            {
                YikeWindowContext yikeContext = YikeWindowContext.CopyOf(runtimeState.LastCapturedYikeContext);
                return "platform=" + normalizedPlatform
                    + "|room=" + TrimSignatureValue(yikeContext.RoomToken);
            }

            FoxWindowContext context = FoxWindowContext.CopyOf(foxWindowContext);
            if (context.Kind == FoxWindowKind.LiveRoom)
            {
                return "platform=" + normalizedPlatform
                    + "|kind=" + (int)context.Kind
                    + "|room=" + TrimSignatureValue(context.RoomToken);
            }

            if (context.Kind == FoxWindowKind.RecordView)
            {
                return "platform=" + normalizedPlatform
                    + "|kind=" + (int)context.Kind
                    + "|total=" + FormatNullableInt(context.RecordTotalMove)
                    + "|end=" + (context.RecordAtEnd ? "1" : "0")
                    + "|fingerprint=" + TrimSignatureValue(context.TitleFingerprint);
            }

            return "platform=" + normalizedPlatform + "|kind=" + (int)context.Kind;
        }

        private static string BuildPlayStateSignature(
            string color,
            string time,
            string playouts,
            string firstPolicy,
            AutoPlayMoveMode moveMode,
            string windowContextSignature)
        {
            return (color ?? string.Empty).Trim()
                + "|time=" + (time ?? string.Empty)
                + "|playouts=" + (playouts ?? string.Empty)
                + "|first=" + (firstPolicy ?? string.Empty)
                + "|mode=" + (int)moveMode
                + "|ctx=" + (windowContextSignature ?? string.Empty);
        }

        private static string TrimSignatureValue(string value)
        {
            return value == null ? string.Empty : value.Trim();
        }

        private static string FormatNullableInt(int? value)
        {
            return value.HasValue ? value.Value.ToString() : string.Empty;
        }

        private static string NormalizeNumericValue(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "0" : value;
        }

        private void ResetRuntimeSyncCaches(
            SyncSessionRuntimeDependencies runtime,
            long observationGeneration)
        {
            ResetSyncCaches(false);
            runtime.OverlayService.Reset();
            runtime.Host.OnSyncCachesReset(observationGeneration);
        }

        private SyncCoordinatorHostSnapshot CaptureSnapshot(SyncSessionRuntimeDependencies runtime)
        {
            SyncCoordinatorHostSnapshot snapshot = runtime.Host.CaptureSnapshot();
            if (snapshot == null)
                throw new InvalidOperationException("Sync coordinator host returned no snapshot.");
            return snapshot;
        }

        private bool TryCaptureSnapshot(SyncSessionRuntimeDependencies runtime, out SyncCoordinatorHostSnapshot snapshot)
        {
            try
            {
                snapshot = CaptureSnapshot(runtime);
                return true;
            }
            catch (SnapshotCaptureCancelledException)
            {
                snapshot = null;
                return false;
            }
        }

        private bool TryCaptureSnapshotOrRevoke(
            SyncSessionRuntimeDependencies runtime,
            out SyncCoordinatorHostSnapshot snapshot,
            int autoPlayGeneration,
            Func<bool> isOperationCurrent)
        {
            if (TryCaptureSnapshot(runtime, out snapshot))
            {
                if (AppConfig.NormalizeAutoPlayColorMode(snapshot.AutoPlayColorMode)
                        == AutoPlayColorMode.FoxAuto
                    && string.IsNullOrWhiteSpace(snapshot.PlayColor))
                {
                    DispatchAutoPlaySnapshotFailure(
                        snapshot,
                        autoPlayGeneration,
                        isOperationCurrent);
                }
                return true;
            }
            DispatchAutoPlayRevocation(autoPlayGeneration, isOperationCurrent, true);
            return false;
        }

        private SyncSessionRuntimeDependencies GetRuntimeDependencies()
        {
            if (runtimeDependencies == null)
                throw new InvalidOperationException("Sync runtime has not been attached.");
            return runtimeDependencies;
        }

        private IntPtr ResolveSelectedWindowHandle(SyncCoordinatorHostSnapshot snapshot)
        {
            if (runtimeState.SelectedWindowHandle != IntPtr.Zero)
                return runtimeState.SelectedWindowHandle;
            return snapshot.SelectedWindowHandle;
        }

        private void ReplaceRuntimeFrame(BoardFrame frame)
        {
            BoardFrame previous = runtimeState.CurrentBoardFrame;
            runtimeState.CurrentBoardFrame = frame;
            DisposeBoardFrame(previous);
        }

        private void ClearRuntimeFrame(
            SyncSessionRuntimeDependencies runtime,
            long observationGeneration)
        {
            ReplaceRuntimeFrame(null);
            runtimeState.CurrentBoardPixelWidth = 0;
            runtimeState.CurrentBoardPixelHeight = 0;
            IWebViewSyncCoordinatorHost webViewHost = runtime == null
                ? null
                : runtime.Host as IWebViewSyncCoordinatorHost;
            if (webViewHost != null)
                webViewHost.OnRuntimeFrameCleared(observationGeneration);
        }

        private static void DisposeBoardFrame(BoardFrame frame)
        {
            if (frame == null || frame.Image == null)
                return;
            frame.Image.Dispose();
            frame.Image = null;
        }

        private sealed class RecognizedSyncSample
        {
            public RecognizedSyncSample(int previousArea, BoardFrame frame, BoardSnapshot snapshot)
            {
                PreviousArea = previousArea;
                Frame = frame;
                Snapshot = snapshot;
            }

            public int PreviousArea { get; private set; }
            public BoardFrame Frame { get; private set; }
            public BoardSnapshot Snapshot { get; private set; }
            public long CacheGeneration { get; set; }
            public bool AllowConfirmation { get; set; }
            public JournalConnection Connection { get; set; }
            public long Number { get; set; }
            public bool Stable { get; set; }
            public void Skip(SyncOutcome reason) => Connection?.Record(Number, new SyncEvent(SyncStage.Dispatch, reason));
            public bool OutboundConsumed { get; set; }
        }

        private sealed class RecognizedSampleProtocolDispatch
        {
            public bool ShouldSendClear { get; set; }
            public string OverlayProtocolLine { get; set; }
            public ProtocolMessage StartMessage { get; set; }
            public RecognizedSyncSample Sample { get; set; }
            public SyncCoordinatorHostSnapshot AutoPlaySnapshot { get; set; }
            public bool AllowAutoPlay { get; set; }
        }
    }
}
