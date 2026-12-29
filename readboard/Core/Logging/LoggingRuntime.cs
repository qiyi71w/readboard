using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Extensions.Logging;

namespace readboard
{
    internal sealed class LoggingRuntimeOptions
    {
        public LaunchOptions LaunchOptions { get; set; }
        public ILoggingClock Clock { get; set; }
        public ILoggingFileSystem FileSystem { get; set; }
        public string LocalAppData { get; set; }
        public bool StartWorkers { get; set; }
        public Action Terminate { get; set; }
    }

    internal sealed class LoggingRuntime : IDisposable
    {
        private readonly object sync = new object();
        private readonly object tailSync = new object();
        private readonly LaunchOptions launchOptions;
        private readonly ILoggingClock clock;
        private readonly ILoggingFileSystem fileSystem;
        private readonly LoggingRecord[] tail = new LoggingRecord[LoggingLimits.CrashTailSize];
        private readonly BoundedLogQueue appQueue = new BoundedLogQueue();
        private readonly BoundedLogQueue traceQueue = new BoundedLogQueue();
        private readonly BoundedLogQueue crashQueue = new BoundedLogQueue();
        private int terminating;
        private readonly ManualResetEventSlim pulse = new ManualResetEventSlim(false);
        private readonly LoggerFactory loggerFactory;
        private readonly ILogger logger;
        private RollingFileSink appSink;
        private RollingFileSink traceSink;
        private RollingFileSink crashSink;
        private LoggingPathResolution pathResolution;
        private string logRoot;
        private LoggingToggle diagnostics;
        private LoggingToggle capture;
        private LoggingToggle trace;
        private LoggingPersistenceHealth captureHealth = LoggingPersistenceHealth.Healthy;
        private LoggingFailureReason launchReason;
        private volatile LoggingPersistenceHealth probeHealth = LoggingPersistenceHealth.Healthy;
        private Action terminate;
        private Thread appWorker;
        private Thread traceWorker;
        private int running;
        private int tailIndex;
        private int tailCount;
        private bool hooksInstalled;
        private volatile bool disposed;
        private readonly long epoch = System.Diagnostics.Stopwatch.GetTimestamp();
        private readonly SyncJournal daily;
        private readonly SyncJournal detailed;
        private long sequence;
        private long connection;
        private ulong session;
        private JournalConnection active;
        internal long Run { get; }

        internal JournalConnection Offer() => new(this, Interlocked.Increment(ref connection));

        internal void Activate(JournalConnection next)
        {
            lock (sync)
            {
                active = next;
                Record(next, 0, new SyncEvent(SyncStage.Connection, SyncOutcome.Ready));
            }
        }

        internal void Disconnect()
        {
            lock (sync)
            {
                active?.Record(0, new SyncEvent(SyncStage.Connection, SyncOutcome.Closed));
                active = null;
                trace = LoggingToggle.Off;
            }
        }

        internal void Record(JournalConnection sender, long frame, SyncEvent value)
        {
            lock (sync)
            {
                if (disposed || sender != active || daily == null)
                    return;
                long us = JournalConnection.Elapsed(epoch);
                if (diagnostics == LoggingToggle.On && value.Stage != SyncStage.Inbound)
                    daily.Submit(++sequence, us, 0, sender.Id, frame, value);
                if (trace == LoggingToggle.On)
                    detailed.Submit(++sequence, us, session, sender.Id, frame, value);
            }
        }

        private LoggingRuntime(LoggingRuntimeOptions options)
        {
            launchOptions = options.LaunchOptions;
            clock = options.Clock ?? new SystemLoggingClock();
            fileSystem = options.FileSystem ?? new RealLoggingFileSystem();
            terminate = options.Terminate;
            diagnostics = launchOptions.DiagnosticsEnabled == true ? LoggingToggle.On : LoggingToggle.Off;
            capture = launchOptions.CaptureEnabled == true ? LoggingToggle.On : LoggingToggle.Off;
            trace = LoggingToggle.Off;

            pathResolution = LoggingPathResolver.Resolve(launchOptions, options.LocalAppData);
            launchReason = pathResolution.InitialReason;
            InitializePersistence(options.StartWorkers);
            if (logRoot != null && launchOptions.LoggingKind == LoggingLaunchKind.Contract)
            {
                Run = (clock.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100 + Random.Shared.Next(100);
                daily = new SyncJournal(logRoot, Run, false, clock, fileSystem);
                detailed = new SyncJournal(logRoot, Run, true, clock, fileSystem);
            }

            loggerFactory = new LoggerFactory(new ILoggerProvider[] { new ReadBoardLoggerProvider(this) });
            logger = loggerFactory.CreateLogger("logging");

            if (options.StartWorkers)
                StartWorkers();
            else
            {
                appSink.Cleanup();
                traceSink.Cleanup();
                crashSink.Cleanup();
            }
        }

        public ILoggerFactory LoggerFactory
        {
            get { return loggerFactory; }
        }

        public ILogger Logger
        {
            get { return logger; }
        }

        public string ProcessSessionId
        {
            get { return launchOptions == null ? null : launchOptions.ProcessSessionId; }
        }

        public string HostSessionId
        {
            get { return launchOptions == null ? null : launchOptions.HostSessionId; }
        }

        public string LogRoot
        {
            get { return logRoot; }
        }

        public string CaptureDirectory
        {
            get { return BoardDebugDiagnosticsPaths.GetCaptureDirectory(logRoot); }
        }

        public static LoggingRuntime Start(LaunchOptions options)
        {
            return Start(new LoggingRuntimeOptions
            {
                LaunchOptions = options,
                Clock = new SystemLoggingClock(),
                FileSystem = new RealLoggingFileSystem(),
                LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                StartWorkers = true
            });
        }

        internal static LoggingRuntime Start(LoggingRuntimeOptions options)
        {
            if (options == null || options.LaunchOptions == null)
                return CreateUnavailable(options);

            try
            {
                return new LoggingRuntime(options);
            }
            catch
            {
                return CreateUnavailable(options);
            }
        }

        public ILogger CreateLogger(string module)
        {
            return loggerFactory.CreateLogger(string.IsNullOrEmpty(module) ? "runtime" : module);
        }

        public BoardDebugDiagnosticsWriter CreateCaptureWriter(Func<bool> legacyEnabled)
        {
            if (legacyEnabled == null)
                throw new ArgumentNullException("legacyEnabled");

            LoggingLaunchKind kind = launchOptions == null
                ? LoggingLaunchKind.Unavailable
                : launchOptions.LoggingKind;
            return new BoardDebugDiagnosticsWriter(new BoardDebugDiagnosticsWriterOptions
            {
                RootDirectory = CaptureDirectory,
                ProcessSessionId = ProcessSessionId,
                IsEnabled = delegate
                {
                    if (kind == LoggingLaunchKind.Legacy)
                        return legacyEnabled();
                    lock (sync)
                        return capture == LoggingToggle.On;
                },
                Clock = clock,
                FileSystem = fileSystem,
                ReportHealth = SetCaptureHealth
            });
        }

        public void SetCaptureHealth(LoggingPersistenceHealth health)
        {
            lock (sync)
                captureHealth = health;
        }


        public LoggingObservedSnapshot Observe()
        {
            lock (sync)
            {
                LoggingPersistenceHealth appHealth = appSink == null
                    ? LoggingPersistenceHealth.Unavailable
                    : appSink.Health;
                LoggingPersistenceHealth traceHealth = traceSink == null
                    ? LoggingPersistenceHealth.Unavailable
                    : traceSink.Health;
                LoggingPersistenceHealth crashHealth = crashSink == null
                    ? LoggingPersistenceHealth.Unavailable
                    : crashSink.Health;
                if (probeHealth > appHealth)
                    appHealth = probeHealth;
                if (daily != null && daily.Health > appHealth)
                    appHealth = daily.Health;
                if (detailed != null && detailed.Health > traceHealth)
                    traceHealth = detailed.Health;
                int appDrops = LoggingWireContract.CombineDropCount(appQueue.DropCount, daily?.Drops ?? 0);
                appDrops = LoggingWireContract.CombineDropCount(appDrops, crashQueue.DropCount);
                int traceDrops = LoggingWireContract.CombineDropCount(traceQueue.DropCount, detailed?.Drops ?? 0);
                LoggingPersistenceHealth persistence = LoggingWireContract.WorstPersistence(
                    appHealth,
                    traceHealth,
                    crashHealth,
                    captureHealth);
                return new LoggingObservedSnapshot
                {
                    ProcessSessionId = ProcessSessionId,
                    HostSessionId = HostSessionId,
                    LogRoot = logRoot,
                    Diagnostics = diagnostics,
                    Capture = capture,
                    Trace = trace,
                    AppHealth = appHealth,
                    TraceHealth = traceHealth,
                    CrashHealth = crashHealth,
                    CaptureHealth = captureHealth,
                    Persistence = persistence,
                    RuntimeDropCount = appDrops,
                    TraceDropCount = traceDrops,
                    DropCount = LoggingWireContract.CombineDropCount(appDrops, traceDrops),
                    Reason = ResolveReason(persistence)
                };
            }
        }

        public LoggingObserved ApplySet(LoggingSetRequest request)
        {
            if (request == null)
                throw new ArgumentNullException("request");

            lock (sync)
            {
                if (request.Diagnostics != LoggingToggle.Unknown)
                    diagnostics = request.Diagnostics;
                if (request.Capture != LoggingToggle.Unknown)
                    capture = request.Capture;
                if (request.Trace == LoggingToggle.On && trace != LoggingToggle.On)
                    session++;
                if (request.Trace != LoggingToggle.Unknown)
                    trace = request.Trace;
                active?.Record(0, new SyncEvent(SyncStage.Control, SyncOutcome.Ok));
            }

            return LoggingWireContract.ToObserved(request.RequestId, Observe());
        }

        public void Write(LoggingRecord record)
        {
            if (record == null || disposed)
                return;

            try
            {
                if (LoggingJsonlSerializer.ContainsSecret(record))
                    return;

                bool traceEnabled;
                bool diagnosticsEnabled;
                lock (sync)
                {
                    traceEnabled = trace == LoggingToggle.On;
                    diagnosticsEnabled = diagnostics == LoggingToggle.On;
                }

                if (record.DiagnosticOnly && !diagnosticsEnabled)
                    return;
                record = LoggingProjection.Project(record, ProcessSessionId, clock.UtcNow);
                if (string.Equals(record.Stream, LoggingStreams.Trace, StringComparison.Ordinal)
                    && !traceEnabled)
                {
                    return;
                }

                if (string.Equals(record.Stream, LoggingStreams.App, StringComparison.Ordinal)
                    || string.Equals(record.Stream, LoggingStreams.Trace, StringComparison.Ordinal))
                {
                    Remember(record);
                }

                if (string.Equals(record.Stream, LoggingStreams.Crash, StringComparison.Ordinal))
                {
                    EnqueueCrash(record);
                    return;
                }
                if (string.Equals(record.Stream, LoggingStreams.Trace, StringComparison.Ordinal))
                {
                    traceQueue.TryEnqueue(record);
                    pulse.Set();
                    return;
                }

                appQueue.TryEnqueue(record);
                pulse.Set();
            }
            catch
            {
            }
        }

        public void WriteSemantic(SemanticMessage message, string module)
        {
            if (message == null)
                return;

            LoggingRecord record = new LoggingRecord();
            record.TimestampUtc = clock.UtcNow;
            record.Level = ParseSemanticLevel(message.Level);
            record.Stream = record.Level <= LogLevel.Debug ? LoggingStreams.Trace : LoggingStreams.App;
            record.EventId = message.Key;
            record.SemanticKey = message.Key;
            Write(record);
        }

        public void WriteDiagnostic(LoggingRecord record)
        {
            if (record == null)
                return;
            record.DiagnosticOnly = true;
            if (string.IsNullOrEmpty(record.Stream))
                record.Stream = LoggingStreams.App;
            Write(record);
        }

        public void RecordCrash(Exception exception, string kind) => EnqueueCrash(CrashSnapshot(exception, kind));

        private void EnqueueCrash(LoggingRecord record)
        {
            if (disposed)
                return;
            crashQueue.TryEnqueue(record);
            pulse.Set();
        }

        private LoggingRecord CrashSnapshot(Exception exception, string kind)
        {
            LoggingRecord record = new LoggingRecord();
            record.TimestampUtc = clock.UtcNow;
            record.Level = LogLevel.Critical;
            record.Stream = LoggingStreams.Crash;
            record.EventId = "runtime.unhandled";
            record.Module = "crash";
            record.Exception = exception;
            record.Fields = new Dictionary<string, LoggingField>();
            record.Fields["kind"] = LoggingField.Safe(kind ?? "unhandled");
            record = LoggingProjection.Project(record, ProcessSessionId, record.TimestampUtc);
            record.CrashTail = SnapshotTail();
            return record;
        }

        public void InstallCrashHandlers()
        {
            InstallCrashHandlers(terminate);
        }

        internal void InstallCrashHandlers(Action terminateAction)
        {
            terminate = terminateAction ?? terminate ?? new Action(TerminateProcess);
            if (hooksInstalled)
                return;
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            }
            catch
            {
            }
            Application.ThreadException += OnThreadException;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            hooksInstalled = true;
        }

        internal void HandleThreadException(Exception exception)
        {
            WriteFatal(CrashSnapshot(exception, "thread"), false);
        }

        internal void HandleUnhandledException(Exception exception, bool isTerminating)
        {
            if (isTerminating)
                WriteFatal(CrashSnapshot(exception, "unhandled"), true);
            else
                RecordCrash(exception, "unhandled");
        }

        internal void HandleUnobservedTaskException(Exception exception)
        {
            RecordCrash(exception, "unobserved");
        }

        public void Drain()
        {
            if (appWorker == null && traceWorker == null)
            {
                Pump(crashQueue, crashSink);
                Pump(appQueue, appSink);
                Pump(traceQueue, traceSink);
                while (daily?.Pump() == true) { }
                while (detailed?.Pump() == true) { }
                return;
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && (appQueue.Count > 0 || traceQueue.Count > 0 || crashQueue.Count > 0))
                pulse.Set();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            Volatile.Write(ref running, 0);
            pulse.Set();
            UninstallCrashHandlers();
            loggerFactory.Dispose();
            if (appWorker == null)
            {
                Pump(crashQueue, crashSink);
                Pump(appQueue, appSink);
                Pump(traceQueue, traceSink);
                daily?.Finish();
                detailed?.Finish();
                pulse.Dispose();
                return;
            }
            // Let a healthy writer seal its segment after the UI returns. A stuck disk
            // cannot keep the process alive past this single bounded grace period.
            new Thread(() =>
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                if (appWorker.Join(250) && traceWorker.Join(Math.Max(0, 250 - (int)elapsed.ElapsedMilliseconds)))
                    pulse.Dispose();
            }) { Name = "readboard-log-close" }.Start();
        }

        private static LoggingRuntime CreateUnavailable(LoggingRuntimeOptions options)
        {
            LaunchOptions launch = options == null ? null : options.LaunchOptions;
            if (launch == null)
            {
                launch = new LaunchOptions
                {
                    LoggingKind = LoggingLaunchKind.Unavailable,
                    ProcessSessionId = null
                };
            }

            LoggingRuntimeOptions safe = new LoggingRuntimeOptions
            {
                LaunchOptions = launch,
                Clock = options == null || options.Clock == null ? new SystemLoggingClock() : options.Clock,
                FileSystem = options == null || options.FileSystem == null
                    ? new RealLoggingFileSystem()
                    : options.FileSystem,
                LocalAppData = options == null ? null : options.LocalAppData,
                StartWorkers = false,
                Terminate = options == null ? null : options.Terminate
            };
            return new LoggingRuntime(safe);
        }

        private void InitializePersistence(bool asynchronous)
        {
            logRoot = pathResolution.AllowsPersistence ? pathResolution.CandidateRoot : null;
            if (logRoot != null && !asynchronous && !fileSystem.TryCreateDirectory(logRoot))
                logRoot = null;
            var initial = logRoot == null ? LoggingPersistenceHealth.Unavailable : LoggingPersistenceHealth.Healthy;
            if (logRoot == null)
            {
                captureHealth = initial;
                if (launchReason == LoggingFailureReason.Applied)
                    launchReason = LoggingFailureReason.PathUnavailable;
            }
            else
                probeHealth = asynchronous ? LoggingPersistenceHealth.Degraded : ProbePersistence(logRoot);
            appSink = new RollingFileSink(LoggingStreams.App, logRoot, clock, fileSystem, initial);
            traceSink = new RollingFileSink(LoggingStreams.Trace, logRoot, clock, fileSystem, initial);
            crashSink = new RollingFileSink(LoggingStreams.Crash, logRoot, clock, fileSystem, initial);
        }

        private LoggingPersistenceHealth ProbePersistence(string root)
        {
            string probePath = Path.Combine(
                root,
                ".readboard-write-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool wrote = fileSystem.TryWriteAllBytes(probePath, Array.Empty<byte>());
            bool removed = fileSystem.TryDelete(probePath);
            if (!wrote)
                return LoggingPersistenceHealth.Unavailable;
            return removed
                ? LoggingPersistenceHealth.Healthy
                : LoggingPersistenceHealth.Degraded;
        }

        private void StartWorkers()
        {
            Volatile.Write(ref running, 1);
            appWorker = new Thread(AppWorkerLoop);
            appWorker.IsBackground = true;
            appWorker.Name = "readboard-app-log";
            appWorker.Start();
            traceWorker = new Thread(TraceWorkerLoop);
            traceWorker.IsBackground = true;
            traceWorker.Name = "readboard-trace-log";
            traceWorker.Start();
        }

        private void AppWorkerLoop()
        {
            if (logRoot != null)
                probeHealth = ProbePersistence(logRoot);
            crashSink.Cleanup();
            WorkerLoop(appQueue, appSink, daily);
        }

        private void TraceWorkerLoop()
        {
            WorkerLoop(traceQueue, traceSink, detailed);
        }

        private void WorkerLoop(BoundedLogQueue queue, RollingFileSink sink, SyncJournal journal)
        {
            sink.Cleanup();
            while (Volatile.Read(ref running) != 0)
            {
                bool wrote = journal?.Pump() == true;
                if (queue == appQueue)
                    wrote |= PumpOnce(crashQueue, crashSink);
                if (!PumpOnce(queue, sink) && !wrote)
                {
                    pulse.Wait(100);
                    pulse.Reset();
                }
            }
            if (queue == appQueue)
                Pump(crashQueue, crashSink);
            journal?.Finish();
            Pump(queue, sink);
        }

        private void Pump(BoundedLogQueue queue, RollingFileSink sink)
        {
            while (PumpOnce(queue, sink))
            {
            }
        }

        private bool PumpOnce(BoundedLogQueue queue, RollingFileSink sink)
        {
            if (!queue.TryDequeue(out LoggingRecord record))
                return false;
            if (!LoggingJsonlSerializer.TrySerialize(record, out string line))
                return true;
            int count = 1;
            System.Text.StringBuilder batch = null;
            while (count < 64 && queue.TryDequeue(out record))
            {
                if (LoggingJsonlSerializer.TrySerialize(record, out string next))
                {
                    batch ??= new System.Text.StringBuilder(line);
                    batch.Append('\n').Append(next);
                    count++;
                }
            }
            if (sink.TryWriteBatch(batch?.ToString() ?? line, out int committed))
                probeHealth = LoggingPersistenceHealth.Healthy;
            else
                queue.NoteFailed(count - committed);
            return true;
        }

        private void WriteFatal(LoggingRecord snapshot, bool clrTerminating)
        {
            // CLR termination cannot be deferred past its callback. The UI instead returns
            // immediately; neither the watchdog nor the writer depends on the thread pool.
            if (Interlocked.Exchange(ref terminating, 1) != 0)
                return;
            try
            {
                var writer = new Thread(() => PersistFatal(snapshot)) { IsBackground = true, Name = "readboard-crash" };
                writer.Start();
                void Finish()
                {
                    // Leave headroom for thread startup and Windows timer granularity.
                    try { writer.Join(100); }
                    finally { RequestTerminate(); }
                }
                if (clrTerminating)
                    Finish();
                else
                    new Thread(Finish) { Name = "readboard-crash-exit" }.Start();
            }
            catch (Exception error) when (error is OutOfMemoryException or ThreadStateException)
            {
                RequestTerminate();
            }
        }

        private void PersistFatal(LoggingRecord snapshot)
        {
            try
            {
                if (LoggingJsonlSerializer.TrySerialize(snapshot, out string line))
                    crashSink.TryWriteBatch(line, out _);
            }
            catch (Exception)
            {
                // This is the last-chance writer. Never recurse into the fatal handler.
            }
        }

        private void Remember(LoggingRecord record)
        {
            lock (tailSync)
            {
                tail[tailIndex] = CloneForTail(record);
                tailIndex = (tailIndex + 1) % tail.Length;
                if (tailCount < tail.Length)
                    tailCount++;
            }
        }

        private IList<LoggingRecord> SnapshotTail()
        {
            lock (tailSync)
            {
                List<LoggingRecord> snapshot = new List<LoggingRecord>(tailCount);
                int start = tailCount == tail.Length ? tailIndex : 0;
                for (int i = 0; i < tailCount; i++)
                {
                    LoggingRecord item = tail[(start + i) % tail.Length];
                    if (item != null)
                        snapshot.Add(item);
                }
                return snapshot;
            }
        }

        private static LoggingRecord CloneForTail(LoggingRecord record)
        {
            return new LoggingRecord
            {
                TimestampUtc = record.TimestampUtc,
                Level = record.Level,
                Stream = record.Stream,
                EventId = record.EventId,
                Module = record.Module,
                SemanticKey = record.SemanticKey
            };
        }

        private LoggingFailureReason ResolveReason(LoggingPersistenceHealth persistence)
        {
            if (launchOptions != null && launchOptions.LoggingKind == LoggingLaunchKind.Legacy)
                return LoggingFailureReason.LegacyHelper;
            if (launchReason == LoggingFailureReason.InvalidRequest)
                return LoggingFailureReason.InvalidRequest;
            if (launchReason == LoggingFailureReason.PathUnavailable)
                return LoggingFailureReason.PathUnavailable;
            if (persistence == LoggingPersistenceHealth.Degraded
                || daily?.Health == LoggingPersistenceHealth.Unavailable
                || detailed?.Health == LoggingPersistenceHealth.Unavailable
                || (appSink != null && appSink.HasWriterFault)
                || (traceSink != null && traceSink.HasWriterFault)
                || (crashSink != null && crashSink.HasWriterFault))
            {
                return LoggingFailureReason.WriterFault;
            }
            if (persistence == LoggingPersistenceHealth.Unavailable)
                return LoggingFailureReason.PathUnavailable;
            return LoggingFailureReason.Applied;
        }

        private static LogLevel ParseSemanticLevel(string level)
        {
            if (string.Equals(level, "TRACE", StringComparison.OrdinalIgnoreCase))
                return LogLevel.Trace;
            if (string.Equals(level, "DEBUG", StringComparison.OrdinalIgnoreCase))
                return LogLevel.Debug;
            if (string.Equals(level, "WARN", StringComparison.OrdinalIgnoreCase)
                || string.Equals(level, "WARNING", StringComparison.OrdinalIgnoreCase))
            {
                return LogLevel.Warning;
            }
            if (string.Equals(level, "ERROR", StringComparison.OrdinalIgnoreCase))
                return LogLevel.Error;
            if (string.Equals(level, "CRITICAL", StringComparison.OrdinalIgnoreCase)
                || string.Equals(level, "FATAL", StringComparison.OrdinalIgnoreCase))
            {
                return LogLevel.Critical;
            }
            return LogLevel.Information;
        }

        private void OnThreadException(object sender, ThreadExceptionEventArgs args)
        {
            HandleThreadException(args == null ? null : args.Exception);
        }

        private void OnUnhandledException(object sender, UnhandledExceptionEventArgs args)
        {
            Exception exception = args == null ? null : args.ExceptionObject as Exception;
            bool terminating = args == null || args.IsTerminating;
            HandleUnhandledException(exception, terminating);
        }

        private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs args)
        {
            Exception exception = args == null ? null : (Exception)args.Exception;
            HandleUnobservedTaskException(exception);
        }

        private void UninstallCrashHandlers()
        {
            if (!hooksInstalled)
                return;
            Application.ThreadException -= OnThreadException;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            hooksInstalled = false;
        }

        private void RequestTerminate() => Interlocked.Exchange(ref terminate, null)?.Invoke();

        private static void TerminateProcess()
        {
            Environment.Exit(1);
        }
    }

    internal sealed class ReadBoardLoggerProvider : ILoggerProvider
    {
        private readonly LoggingRuntime runtime;

        public ReadBoardLoggerProvider(LoggingRuntime runtime)
        {
            this.runtime = runtime;
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new ReadBoardLogger(runtime, categoryName);
        }

        public void Dispose()
        {
        }
    }

    internal sealed class ReadBoardLogger : ILogger
    {
        private readonly LoggingRuntime runtime;
        private readonly string module;

        public ReadBoardLogger(LoggingRuntime runtime, string module)
        {
            this.runtime = runtime;
            this.module = module;
        }

        public IDisposable BeginScope<TState>(TState state)
        {
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            if (logLevel == LogLevel.None)
                return false;
            if (logLevel <= LogLevel.Debug)
            {
                LoggingObservedSnapshot snapshot = runtime.Observe();
                return snapshot.Trace == LoggingToggle.On;
            }
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            string name = eventId.Name;
            if (string.IsNullOrEmpty(name) && eventId.Id != 0)
                name = "runtime.event." + eventId.Id.ToString(CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(name))
                name = TryOriginalFormat(state);
            if (string.IsNullOrEmpty(name) || name.IndexOf(' ') >= 0 || name.IndexOf('{') >= 0)
                name = "runtime.log";

            LoggingRecord record = new LoggingRecord();
            record.Level = logLevel;
            record.Stream = logLevel <= LogLevel.Debug ? LoggingStreams.Trace : LoggingStreams.App;
            record.EventId = name;
            record.Module = module;
            record.Exception = exception;
            record.SemanticKey = name;
            runtime.Write(record);
        }

        private static string TryOriginalFormat<TState>(TState state)
        {
            IReadOnlyList<KeyValuePair<string, object>> values = state as IReadOnlyList<KeyValuePair<string, object>>;
            if (values == null)
                return state as string;
            for (int i = 0; i < values.Count; i++)
            {
                if (string.Equals(values[i].Key, "{OriginalFormat}", StringComparison.Ordinal))
                    return values[i].Value as string;
            }
            return null;
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new NullScope();

            public void Dispose()
            {
            }
        }
    }

    internal static partial class ReadBoardLogMessages
    {
        [LoggerMessage(EventId = 2001, Level = LogLevel.Information, Message = "logging.runtime.started")]
        public static partial void RuntimeStarted(ILogger logger);
    }
}
