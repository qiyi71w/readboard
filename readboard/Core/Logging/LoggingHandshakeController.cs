using System;

namespace readboard
{
    internal sealed class LoggingHandshakeController
    {
        private readonly LaunchOptions launchOptions;
        private readonly LoggingRuntime runtime;
        private readonly Action<string> send;
        private bool advertised;
        private string offer;
        private JournalConnection candidate;
        private volatile JournalConnection active;
        internal JournalConnection Active => active;
        private volatile HistoryControl history;
        internal CaptureHistory History => history?.History;

        // Serialize the session boundary with both applying a grant and reporting its epoch.
        // No transport sends under this lock: the coordinator can stop from a worker thread.
        private readonly object sessionGate = new();
        private long nextSession, session;

        internal void BeginHistorySession()
        {
            lock (sessionGate)
                session = ++nextSession;
        }

        internal void EndHistorySession()
        {
            lock (sessionGate)
            {
                session = 0;
                History?.StopSession();
            }
        }

        internal void Disconnect()
        {
            history?.History?.Close();
            history = null;
            advertised = false;
            offer = null;
            candidate = null;
            if (active != null && active.Sending != 0)
                active.Record(active.Sending, new SyncEvent(SyncStage.Dispatch, SyncOutcome.Disconnected));
            active = null;
            runtime?.Disconnect();
        }

        public LoggingHandshakeController(
            LaunchOptions launchOptions,
            LoggingRuntime runtime,
            Action<string> send)
        {
            this.launchOptions = launchOptions;
            this.runtime = runtime;
            this.send = send;
        }

        public void EmitCapability()
        {
            if (launchOptions == null
                || runtime == null
                || send == null
                || !launchOptions.ShouldEmitLoggingCapability)
            {
                return;
            }

            LoggingCapability capability = LoggingWireContract.ToCapability(runtime.Observe());
            if (string.IsNullOrEmpty(capability.ProcessSessionId)
                || !LoggingWireContract.IsOpaqueId(capability.ProcessSessionId))
            {
                return;
            }

            advertised = launchOptions.LoggingKind == LoggingLaunchKind.Contract && runtime.LogRoot != null;
            send(LoggingWireContract.FormatCapability(capability));
        }

        public bool TryHandleInbound(string rawLine)
        {
            if (rawLine != null && rawLine.StartsWith("readboardHistory", StringComparison.Ordinal))
            {
                if (active != null && rawLine.Length <= 256)
                {
                    history ??= new HistoryControl(runtime, active.Id);
                    string response;
                    lock (sessionGate)
                        response = history.Handle(rawLine, session);
                    if (response != null)
                        send(response);
                }
                return true;
            }
            if (rawLine != null && rawLine.StartsWith("readboardJournal", StringComparison.Ordinal))
            {
                if (!advertised || active != null || rawLine.Length > 256)
                    return true;
                string[] fields = rawLine.Split(' ');
                if (fields.Length == 3 && fields[0] == ProtocolKeywords.JournalOpen
                    && fields[1] == runtime.ProcessSessionId && LoggingWireContract.IsOpaqueId(fields[2])
                    && fields[2].Length <= 64)
                {
                    candidate = runtime.Offer();
                    offer = FormattableString.Invariant($" {fields[1]} {fields[2]} {runtime.Run} {candidate.Id}");
                    send(ProtocolKeywords.JournalReady + offer);
                }
                else if (offer != null && rawLine == ProtocolKeywords.JournalAccept + offer)
                {
                    runtime.Activate(candidate);
                    active = candidate;
                    offer = null;
                }
                return true;
            }
            if (!LoggingWireContract.IsLoggingControlLine(rawLine))
                return false;

            if (launchOptions == null || !launchOptions.ShouldEmitLoggingObserved)
                return true;

            LoggingSetRequest request;
            if (!LoggingWireContract.TryParseSet(rawLine, out request) || runtime == null || send == null)
                return true;

            LoggingObserved observed = runtime.ApplySet(request);
            string line;
            if (LoggingWireContract.TryFormatObserved(launchOptions, observed, out line))
                send(line);
            return true;
        }
    }
}
