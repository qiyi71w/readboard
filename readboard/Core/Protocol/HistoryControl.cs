using System;
using System.Globalization;
using System.IO;

namespace readboard
{
    // Serialized with the journal handshake and outbound board batches. Never wait for I/O here.
    internal sealed class HistoryControl(LoggingRuntime runtime, long connection)
    {
        private readonly string identity = FormattableString.Invariant($"{runtime.ProcessSessionId} {runtime.Run} {connection}");
        private string nonce;
        private long lastRequest;
        private volatile CaptureHistory history;
        internal CaptureHistory History => history;

        private static bool Number(string text, out long value) =>
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;

        internal string Handle(string line, long session)
        {
            string[] fields = line.Split(' ');
            if (fields.Length < 5 || !line.AsSpan(fields[0].Length + 1).StartsWith(identity + " ", StringComparison.Ordinal))
                return null;
            if (fields[0] == ProtocolKeywords.HistoryOpen && fields.Length == 5
                && Number(fields[4], out long open) && open > lastRequest)
            {
                nonce ??= Guid.NewGuid().ToString("N");
                lastRequest = open;
                return FormattableString.Invariant($"{ProtocolKeywords.HistoryReady} {identity} {open} {nonce} 2");
            }
            if (fields.Length < 6 || nonce == null || fields[4] != nonce
                || !Number(fields[5], out long request) || request <= lastRequest)
                return null;
            if (fields[0] == ProtocolKeywords.HistorySet && fields.Length == 11
                && Number(fields[6], out long generation) && generation < long.MaxValue
                && fields[7] is "off" or "normal" or "all" or "clear"
                && Number(fields[8], out long bytes) && bytes is >= 1024 and <= 1099511627776
                && Number(fields[9], out long days) && days <= 365
                && long.TryParse(fields[10], NumberStyles.None, CultureInfo.InvariantCulture, out long target)
                && (fields[7] == "all" ? target > 0 : target == 0))
            {
                history ??= new CaptureHistory(Path.Combine(runtime.LogRoot, "boards-v1"), runtime.Run, connection);
                // A stale boost can still carry a limits change. Apply it at normal sampling.
                string mode = fields[7] == "all" && target != session ? "normal" : fields[7];
                if (!history.Set(generation, mode, bytes, (int)days))
                    return null;
            }
            else if (fields[0] != ProtocolKeywords.HistoryQuery || fields.Length != 6 || history == null)
                return null;
            lastRequest = request;
            return FormattableString.Invariant($"{ProtocolKeywords.HistoryObserved} {identity} {nonce} {request} {history.Observe()} {session}");
        }
    }
}
