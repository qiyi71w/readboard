using System;
using System.Collections.Generic;
using System.IO;

namespace readboard
{
    // Never hand a caller-owned dictionary, exception or formatted message to a writer.
    internal static class LoggingProjection
    {
        public static string Failure(Exception error) => error switch
        {
            UnauthorizedAccessException => "access",
            IOException => "io",
            TimeoutException => "timeout",
            OperationCanceledException => "cancelled",
            InvalidOperationException => "invalid-operation",
            ArgumentException => "argument",
            _ => "unknown"
        };

        public static LoggingRecord Project(LoggingRecord source, string process, DateTime utc)
        {
            string name = source.EventId switch
            {
                "fox.autoplay.request" or "fox.autoplay.players" or "fox.autoplay.window"
                    or "fox.autoplay.play-dispatched" or "runtime.unhandled" or "RuntimeStarted"
                    or "WebView_hostConnected" or "WebView_hostReadyLog" or "WebView_boardSent"
                    or "WebView_continuousSyncStarted" or "WebView_continuousSyncStopped"
                    or "WebView_quickSyncStarted" or "WebView_quickSyncStopped" => source.EventId,
                _ => source.SemanticKey == null ? "runtime.log" : "ui.message"
            };
            var result = new LoggingRecord
            {
                TimestampUtc = utc,
                Level = source.Level,
                DiagnosticOnly = source.DiagnosticOnly,
                Stream = source.Stream switch
                {
                    LoggingStreams.Crash => LoggingStreams.Crash,
                    LoggingStreams.Trace => LoggingStreams.Trace,
                    null or "" when source.Level <= Microsoft.Extensions.Logging.LogLevel.Debug => LoggingStreams.Trace,
                    _ => LoggingStreams.App
                },
                EventId = name,
                ProcessSessionId = process,
                SemanticKey = source.SemanticKey == null ? null : name
            };
            if (source.Exception != null)
                Add("failure", Failure(source.Exception));
            if (source.Fields != null)
            {
                foreach (var pair in source.Fields)
                {
                    if (pair.Value?.Privacy != LoggingPrivacy.Safe)
                        continue;
                    object value = pair.Value.Value;
                    switch (pair.Key)
                    {
                        case "windowRevision" or "playerCount" when value is int:
                        case "bindingInvalidated" or "roomChanged" or "sampled" or "forced" or "cacheKnown"
                            or "identityConfigured" or "autoPlayEnabled" or "keepSync" or "twoWaySync"
                            or "canSend" when value is bool:
                        case "cachedColor" or "observedColor" or "color" when value is "black" or "white":
                        case "kind" when value is "thread" or "unhandled" or "unobserved":
                            Add(pair.Key, value);
                            break;
                        case "kind" or "previousKind" or "roomState" or "previousState" or "platform"
                            or "selectedMode" or "colorMode" or "moveMode" or "status" or "cachedStatus" or "observedStatus"
                            when value is FoxWindowKind or FoxLiveRoomState or SyncMode or AutoPlayColorMode
                                or AutoPlayMoveMode or AutoPlayColorStatus:
                            if (Enum.IsDefined(value.GetType(), value))
                                Add(pair.Key, value.ToString());
                            break;
                    }
                }
            }
            return result;

            void Add(string key, object value)
            {
                result.Fields ??= new Dictionary<string, LoggingField>();
                result.Fields[key] = LoggingField.Safe(value);
            }
        }
    }
}
