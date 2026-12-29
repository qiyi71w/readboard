using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace readboard
{
    // Only immutable, already cropped samples leave the capture thread. No I/O under gate.
    internal sealed class CaptureHistory
    {
        private sealed record Grant(long Generation, string Mode, long Bytes, int Days, Guid Session);
        private readonly record struct Sample(RecordedFrame Frame, bool Reset);
        private readonly Queue<Sample> pending = new();
        private const long QueueBytes = 64L << 20;
        private readonly object gate = new();
        private readonly long run, connection, started;
        private readonly TimeProvider clock;
        private readonly BoardHistoryStore store;
        private readonly Task worker;
        private volatile Grant grant;
        private volatile bool closed;
        private bool clear;
        private long queuedBytes, applied;
        private string state = "pending";
        private HistoryStatus status = new(0, 0, 0, default);
        private TaskCompletionSource flush;
        private HistoryGap failed, dropped;
        private RecordedFrame before;
        private long lastSelected, lastCheck, lastFailure;
        private bool afterMove, failing, reset, boosted;

        internal CaptureHistory(string directory, long run, long connection, TimeProvider clock = null,
            Action<string, string> move = null, Func<string, Stream> create = null)
        {
            this.run = run;
            this.connection = connection;
            this.clock = clock ?? TimeProvider.System;
            started = this.clock.GetTimestamp();
            store = new BoardHistoryStore(directory, move ?? File.Move,
                create ?? (path => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete)));
            worker = Task.Factory.StartNew(Write, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        internal long Permission => grant is { Mode: "normal" or "all" } current && !closed ? current.Generation : 0;

        internal bool Set(long generation, string mode, long bytes = 2L << 30, int days = 7)
        {
            lock (gate)
            {
                if (closed || generation <= (grant?.Generation ?? 0))
                    return false;
                clear |= mode == "clear";
                boosted = mode == "all";
                grant = new Grant(generation, mode == "clear" ? "off" : mode, bytes, days, Guid.NewGuid());
                if (grant.Mode != "off")
                    foreach (var sample in pending)
                        dropped = dropped.Add(sample.Frame.UtcTicks, sample.Frame.UtcTicks);
                pending.Clear();
                queuedBytes = lastSelected = lastCheck = lastFailure = 0;
                failing = afterMove = reset = false;
                before = default;
                state = "pending";
                Monitor.Pulse(gate);
                return true;
            }
        }

        internal void StopSession()
        {
            lock (gate)
            {
                // A stop changes sampling, not consent. Drain authorized pre-stop frames.
                boosted = false;
                before = default;
                afterMove = failing = false;
                reset = true;
                FlushAsync();
            }
        }

        internal Task Close()
        {
            lock (gate)
            {
                closed = true;
                before = default;
                pending.Clear();
                Monitor.Pulse(gate);
                return worker;
            }
        }

        internal Task FlushAsync()
        {
            lock (gate)
            {
                if (closed)
                    return worker;
                flush ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                Monitor.Pulse(gate);
                return flush.Task;
            }
        }

        internal string Observe()
        {
            lock (gate)
            {
                var stats = status.Stats;
                var failures = stats.Failed.Add(failed.First, failed.Last, failed.Count);
                var losses = stats.Dropped.Add(dropped.First, dropped.Last, dropped.Count);
                string mode = boosted ? "all" : grant.Mode == "all" ? "normal" : grant.Mode;
                return FormattableString.Invariant($"{grant.Generation} {mode} {state} {applied} {grant.Bytes} {grant.Days} {status.Bytes} {status.First} {status.Last} {failures} {losses} {stats.Removed} {stats.Damaged} {pending.Count} {queuedBytes}");
            }
        }

        internal void Placement()
        {
            lock (gate)
            {
                if (Permission == 0)
                    return;
                Select(before);
                afterMove = true;
            }
        }

        internal void Capture(long permission, long frame, BoardFrame board, BoardViewport viewport,
            int? selection, int changes, bool invalid)
        {
            if (permission == 0 || permission != Permission)
                return;
            RecordedFrame next = RecordedFrame.Capture(frame, clock.GetUtcNow().UtcTicks,
                clock.GetElapsedTime(started).Ticks, board, viewport, selection);
            lock (gate)
            {
                if (permission != Permission || frame <= lastSelected || frame <= before.Number)
                    return;
                bool bad = invalid || next.Pixels == null;
                bool newFailure = bad && (!failing || next.ElapsedTicks - lastFailure >= 10 * TimeSpan.TicksPerSecond);
                if (bad)
                    failed = failed.Add(next.UtcTicks, next.UtcTicks);
                if (newFailure)
                    lastFailure = next.ElapsedTicks;
                bool changed = !bad && (changes != 0 || before.Pixels == null || before.Region != next.Region);
                if (changed || (newFailure && !failing))
                    Select(before);
                if (afterMove || newFailure || (!bad && (changed || failing
                    || next.ElapsedTicks - lastCheck >= TimeSpan.TicksPerMinute))
                    || (boosted && next.Pixels != null && !next.Pixels.AsSpan().SequenceEqual(before.Pixels)))
                    Select(next);
                before = next.Pixels == null ? default : next;
                afterMove = false;
                failing = bad;
            }
        }

        private void Select(RecordedFrame frame)
        {
            if (frame.Number <= lastSelected)
                return;
            lastSelected = frame.Number;
            lastCheck = frame.ElapsedTicks;
            long size = frame.Pixels?.Length ?? 0;
            if (pending.Count >= 8 || queuedBytes + size > QueueBytes)
            {
                dropped = dropped.Add(frame.UtcTicks, frame.UtcTicks);
                reset = true;
                return;
            }
            pending.Enqueue(new Sample(frame, reset));
            reset = false;
            queuedBytes += size;
            Monitor.Pulse(gate);
        }

        private void Write()
        {
            Grant current = null;
            BoardFrameGroup group = null;
            string imageHealth = "ready";
            bool maintenanceFailed = false;
            long opened = 0;
            using var owner = store;
            while (true)
            {
                Sample sample = default;
                TaskCompletionSource barrier = null;
                bool erase;
                lock (gate)
                {
                    if (!closed && grant == current && pending.Count == 0 && flush == null)
                        Monitor.Wait(gate, TimeSpan.FromSeconds(group == null ? 10 : 2));
                    if (closed)
                    {
                        flush?.TrySetResult();
                        break;
                    }
                    if (grant == null)
                        continue;
                    if (grant != current)
                    {
                        if (group != null && grant.Mode != "off")
                            Drop(group.Range);
                        current = grant;
                        group = null;
                        if (grant.Mode == "off" || imageHealth != "storage")
                            imageHealth = "ready";
                    }
                    erase = clear;
                    if (pending.TryDequeue(out sample))
                        queuedBytes -= sample.Frame.Pixels?.Length ?? 0;
                    else
                    {
                        barrier = flush;
                        flush = null;
                    }
                }

                // A control request can retire a sample while maintenance or encoding is running.
                // The publication check uses the grant reference, never just its mode.
                long now = clock.GetUtcNow().UtcTicks;
                long cutoff = now - current.Days * TimeSpan.TicksPerDay;
                bool publishing = false;
                try
                {
                    store.Open(now);
                    if (erase)
                    {
                        store.Maintain(current.Bytes, cutoff, true);
                        lock (gate)
                        {
                            if (grant == current)
                            {
                                clear = false;
                                failed = dropped = default;
                            }
                        }
                    }
                    if (applied != current.Generation || maintenanceFailed)
                        store.Maintain(current.Bytes, cutoff);
                    maintenanceFailed = false;
                    if (sample.Frame.Number != 0)
                    {
                        if (group != null && (sample.Reset || !group.TryAppend(sample.Frame)))
                            Publish();
                        if (group == null)
                        {
                            group = new BoardFrameGroup(current.Session, sparse: true);
                            opened = sample.Frame.ElapsedTicks;
                            group.TryAppend(sample.Frame);
                        }
                        if (group.Full || sample.Frame.ElapsedTicks - opened >= TimeSpan.TicksPerMinute)
                            Publish();
                    }
                    else
                    {
                        if (group != null)
                            Publish();
                        CollectStats();
                        store.Maintain(current.Bytes, cutoff);
                    }
                }
                catch (Exception error) when (BoardHistoryStore.Recoverable(error))
                {
                    if (publishing)
                        imageHealth = "storage";
                    else
                        maintenanceFailed = true;
                    lock (gate)
                    {
                        if (group != null && !group.Empty)
                            Drop(group.Range);
                        if (sample.Frame.Number > (group?.LastNumber ?? 0))
                            dropped = dropped.Add(sample.Frame.UtcTicks, sample.Frame.UtcTicks);
                    }
                    group = null;
                }
                var observed = store.IsOpen ? store.Status : status;
                lock (gate)
                {
                    status = observed;
                    if (grant == current)
                    {
                        state = maintenanceFailed ? "storage" : imageHealth;
                        applied = current.Generation;
                    }
                }
                barrier?.TrySetResult();

                void Publish()
                {
                    CollectStats();
                    publishing = true;
                    string result = store.Publish(group, new HistoryKey(run, connection, current.Generation,
                        current.Session, group.FirstNumber), current.Bytes, cutoff, () => closed || current != grant);
                    publishing = false;
                    if (result != null)
                    {
                        lock (gate)
                            if (result != "retired" || (!closed && grant.Mode != "off"))
                                Drop(group.Range);
                    }
                    if (result != "retired")
                        imageHealth = result ?? "ready";
                    group = null;
                }
            }

            // Only the background owner attempts this final bounded summary write.
            if (store.IsOpen)
            {
                CollectStats();
                try { store.Save(); }
                catch (Exception error) when (BoardHistoryStore.Recoverable(error))
                {
                    lock (gate)
                        state = "storage";
                }
            }

            void Drop(HistoryRange range) => dropped = dropped.Add(range.First, range.Last, range.Count);

            void CollectStats()
            {
                lock (gate)
                {
                    if (failed.Count == 0 && dropped.Count == 0)
                        return;
                    store.Merge(failed, dropped);
                    status = store.Status;
                    failed = dropped = default;
                }
            }
        }
    }
}
