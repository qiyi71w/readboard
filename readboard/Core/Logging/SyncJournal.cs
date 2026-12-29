using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace readboard
{
    internal enum SyncStage { Connection, Capture, Recognition, Dispatch, Pending, Attempt, Confirmation, Result, Authorization, Control, Inbound }
    internal enum SyncOutcome
    {
        Ready, Closed, Ok, Failed, Invalid, Retry, Unchanged, Prime, Retired, Sent, StableSent,
        Disconnected, Queued, Rejected, Waiting, Visible, Absent, Cancelled, Skipped, Exception,
        Enabled, Disabled, Unknown, Received, Timeout
    }

    // No reference fields: queued samples never own a board, message, identifier or exception.
    internal readonly record struct SyncEvent(SyncStage Stage, SyncOutcome Outcome, long DurationUs = 0,
        long Move = 0, int Changes = -1, LastMoveSource Source = LastMoveSource.None,
        int Path = 0, int Failure = 0, bool Cached = false, bool Rebuild = false,
        int Black = 0, int White = 0, int Rows = 0, bool Verify = false);

    internal sealed class JournalConnection
    {
        private readonly LoggingRuntime runtime;
        private long nextFrame;
        private long nextMove;
        internal long Sending { get; set; }
        internal long Id { get; }

        internal JournalConnection(LoggingRuntime runtime, long id)
        {
            this.runtime = runtime;
            Id = id;
        }

        internal long NextFrame() => Interlocked.Increment(ref nextFrame);
        internal long NextMove() => Interlocked.Increment(ref nextMove);
        internal string Header(long frame) => FormattableString.Invariant(
            $"{ProtocolKeywords.JournalFrame} {runtime.Run} {Id} {frame}");
        internal void Record(long frame, SyncEvent value) => runtime.Record(this, frame, value);
        internal static long Elapsed(long start) => Stopwatch.GetElapsedTime(start).Ticks / 10;
    }

    // One writer per channel. Queue transfer and loss accounting are the only shared operations.
    internal sealed class SyncJournal
    {
        private readonly record struct Entry(long Seq, long Us, ulong Session, long Connection,
            long Frame, SyncEvent Value, long Lost = 0, long LastUs = 0, bool Storage = false);
        private const int BatchSize = 128;
        private const int LossSlots = 64;
        private readonly Queue<Entry> pending = new(LoggingLimits.QueueCapacity);
        private readonly List<Entry> losses = new(LossSlots);
        private readonly Entry[] batch = new Entry[BatchSize];
        private readonly MemoryStream buffer = new();
        private readonly int[] ends = new int[BatchSize];
        private readonly JournalSegments segments;
        private int dropped;
        private static readonly JsonSerializerOptions Format = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,

            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };

        internal SyncJournal(string root, long run, bool trace, ILoggingClock clock, ILoggingFileSystem fs)
        {
            segments = new JournalSegments(root, run, trace ? "trace" : "daily", clock, fs);
        }

        internal int Drops => Volatile.Read(ref dropped);
        internal LoggingPersistenceHealth Health => segments.Health;

        internal void Submit(long seq, long us, ulong session, long connection, long frame, SyncEvent value)
        {
            var entry = new Entry(seq, us, session, connection, frame, value);
            lock (pending)
            {
                bool detail = value.Stage == SyncStage.Inbound || value.Outcome is SyncOutcome.Unchanged
                    || (value.Stage is SyncStage.Capture or SyncStage.Recognition && value.Outcome == SyncOutcome.Ok);
                if (pending.Count >= (detail ? LoggingLimits.QueueCapacity / 2 : LoggingLimits.QueueCapacity))
                    Lose(entry, false);
                else
                    pending.Enqueue(entry);
            }
        }

        private void Lose(Entry item, bool storage)
        {
            if (item.Lost == 0)
            {
                if (dropped < int.MaxValue)
                    dropped++;
                item = item with { Lost = 1, LastUs = item.Us, Storage = storage, Frame = 0, Value = default };
            }
            int slot = FindSlot(item);
            if (slot < 0 && losses.Count >= LossSlots - 2)
            {
                item = item with { Session = ulong.MaxValue, Connection = 0 };
                slot = FindSlot(item);
            }
            if (slot < 0)
            {
                losses.Add(item);
                return;
            }
            Entry prior = losses[slot];
            losses[slot] = prior with { Seq = Math.Min(prior.Seq, item.Seq), Us = Math.Min(prior.Us, item.Us),
                Lost = prior.Lost + item.Lost, LastUs = Math.Max(prior.LastUs, item.LastUs) };
        }

        // Merge gap markers by their first lost sequence, not by when storage recovered.
        private int FindSlot(Entry item)
        {
            for (int i = 0; i < losses.Count; i++)
                if (losses[i].Session == item.Session && losses[i].Connection == item.Connection && losses[i].Storage == item.Storage)
                    return i;
            return -1;
        }

        private int TakeBatch()
        {
            int count = 0;
            lock (pending)
            {
                losses.Sort((a, b) => a.Seq.CompareTo(b.Seq));
                int index = 0;
                while (count < BatchSize)
                {
                    bool have = pending.TryPeek(out Entry next);
                    if (index < losses.Count && (!have || losses[index].Seq < next.Seq))
                        batch[count++] = losses[index++];
                    else if (have)
                        batch[count++] = pending.Dequeue();
                    else
                        break;
                }
                losses.RemoveRange(0, index);
            }
            return count;
        }

        internal bool Pump() => PumpBatch() == BatchResult.Written;

        private enum BatchResult { Idle, Written, Failed }

        private BatchResult PumpBatch()
        {
            int count = TakeBatch();
            if (count == 0)
            {
                segments.MaintainIdle();
                return BatchResult.Idle;
            }
            buffer.SetLength(0);
            using var writer = new Utf8JsonWriter(buffer);
            for (int i = 0; i < count; i++)
            {
                Entry item = batch[i];
                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteNumber("seq", item.Seq);
                writer.WriteNumber("us", item.Us);
                writer.WriteNumber("session", item.Session);
                writer.WriteNumber("connection", item.Connection);
                writer.WriteNumber("frame", item.Frame);
                writer.WriteStartObject("event");
                if (item.Lost != 0)
                {
                    writer.WriteStartObject("gap");
                    writer.WriteNumber("count", item.Lost);
                    writer.WriteNumber("first_us", item.Us);
                    writer.WriteNumber("last_us", item.LastUs);
                    writer.WriteString("reason", item.Storage ? "storage" : "overload");
                    writer.WriteEndObject();
                }
                else
                {
                    writer.WritePropertyName("sync");
                    JsonSerializer.Serialize(writer, item.Value, Format);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
                writer.Flush();
                buffer.WriteByte(10);
                ends[i] = (int)buffer.Length;
            }
            int written = segments.Write(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            if (written == buffer.Length)
                return BatchResult.Written;
            lock (pending)
            {
                for (int i = 0; i < count; i++)
                    if (ends[i] > written)
                        Lose(batch[i], true);
            }
            return BatchResult.Failed;
        }

        internal void Finish()
        {
            // One further batch can carry the storage gap after a transient failure.
            int failures = 0;
            while (failures < 2)
            {
                var result = PumpBatch();
                if (result == BatchResult.Idle)
                    break;
                if (result == BatchResult.Failed)
                    failures++;
            }
            segments.Close();
        }
    }
}
