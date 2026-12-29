using System;
using System.Collections.Generic;
using System.IO;

namespace readboard
{
    internal readonly record struct HistoryGap(long Count, long First, long Last)
    {
        internal HistoryGap Add(long first, long last, long count = 1) => count == 0 ? this : new(
            Count + count, Count == 0 ? first : Math.Min(first, First), Math.Max(last, Last));

        public override string ToString() => FormattableString.Invariant($"{Count} {First} {Last}");
    }

    // File expiry covers every record; coverage only includes records with pixels.
    internal readonly record struct HistoryRange(int Count, long First, long Last, long FirstImage, long LastImage)
    {
        internal HistoryRange Include(long ticks, bool image) => new(Count + 1,
            Count == 0 ? ticks : Math.Min(First, ticks), Math.Max(Last, ticks),
            image && (FirstImage == 0 || ticks < FirstImage) ? ticks : FirstImage,
            image ? Math.Max(LastImage, ticks) : LastImage);
    }

    internal readonly record struct HistoryStats(HistoryGap Failed, HistoryGap Dropped, HistoryGap Removed, HistoryGap Damaged);
    internal sealed record HistoryStatus(long Bytes, long First, long Last, HistoryStats Stats);

    internal readonly record struct HistoryKey(long Run, long Connection, long Generation, Guid Session, long Frame)
    {
        internal string FileName => FormattableString.Invariant($"rb-{Run}-{Connection}-{Generation}-{Session:N}-{Frame}.rbg");

        internal static bool TryParse(string name, out HistoryKey key)
        {
            key = default;
            if (!name.EndsWith(".rbg", StringComparison.Ordinal))
                return false;
            string[] parts = name[..^4].Split('-');
            if (parts.Length != 6 || parts[0] != "rb" || !long.TryParse(parts[1], out long run) || run <= 0
                || !long.TryParse(parts[2], out long connection) || connection <= 0
                || !long.TryParse(parts[3], out long generation) || generation <= 0
                || !Guid.TryParseExact(parts[4], "N", out Guid session)
                || !long.TryParse(parts[5], out long frame) || frame <= 0)
                return false;
            key = new(run, connection, generation, session, frame);
            return key.FileName == name;
        }

        internal IEnumerable<DecodedBoardFrame> Read(string directory)
        {
            string path = Path.Combine(directory, FileName);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
            bool first = true;
            foreach (DecodedBoardFrame item in BoardFrameGroup.Read(path, managed: true))
            {
                if (item.Session != Session || (first && item.Number != Frame))
                    throw new InvalidDataException();
                first = false;
                yield return item;
            }
        }
    }

    // One background owner per root. Readers never need the lease: an open file pins a whole group.
    internal sealed class BoardHistoryStore(string directory, Action<string, string> move,
        Func<string, Stream> create) : IDisposable
    {
        private sealed record Entry(string Path, long Size, HistoryRange Range);
        private static SortedSet<Entry> Index(Func<HistoryRange, long> field) => new(
            Comparer<Entry>.Create((a, b) =>
            {
                int order = field(a.Range).CompareTo(field(b.Range));
                return order != 0 ? order : string.CompareOrdinal(a.Path, b.Path);
            }));

        private readonly SortedSet<Entry> groups = Index(r => r.First);
        private readonly SortedSet<Entry> starts = Index(r => r.FirstImage);
        private readonly SortedSet<Entry> ends = Index(r => r.LastImage);
        private const int SummaryBytes = 4 * 3 * sizeof(long);
        private const int Reserve = 2 * SummaryBytes;
        private readonly string summary = Path.Combine(directory, "history-v1.bin");
        private FileStream lease;
        private IEnumerator<FileInfo> recovery;
        private FileInfo retry;
        private long bytes;
        private HistoryStats stats;
        private bool dirty;
        internal bool IsOpen => lease != null && recovery == null;
        internal HistoryStatus Status => new(bytes + (stats == default ? 0 : SummaryBytes),
            starts.Min?.Range.FirstImage ?? 0, ends.Max?.Range.LastImage ?? 0, stats);

        internal static bool Recoverable(Exception error) => error is IOException or InvalidDataException
            or UnauthorizedAccessException or OpenCvSharp.OpenCVException or System.Runtime.InteropServices.ExternalException;

        internal void Open(long now)
        {
            if (IsOpen)
                return;
            if (lease == null)
                BeginRecovery(now);
            // Keep the lease, index and cursor when a single group is busy. An
            // arriving sample may retry that file, never the decoded prefix.
            while (true)
            {
                if (retry == null)
                {
                    try
                    {
                        if (!recovery.MoveNext())
                            break;
                        retry = recovery.Current;
                    }
                    catch
                    {
                        Dispose();
                        throw;
                    }
                }
                Recover(retry, now);
                retry = null;
            }
            Save();
            recovery.Dispose();
            recovery = null;
        }

        private void BeginRecovery(long now)
        {
            DirectoryInfo root = Directory.CreateDirectory(directory);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException();
            lease = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                bytes = 0;
                groups.Clear();
                starts.Clear();
                ends.Clear();
                stats = default;
                dirty = false;
                LoadSummary(now);
                recovery = root.EnumerateFiles("rb-*").GetEnumerator();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Recover(FileInfo file, long now)
        {
            bool part = file.Name.EndsWith(".part", StringComparison.Ordinal);
            if (!HistoryKey.TryParse(part ? file.Name[..^5] : file.Name, out var key)
                || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return;
            if (!part)
            {
                try
                {
                    HistoryRange range = default;
                    foreach (var frame in key.Read(directory))
                        range = range.Include(frame.UtcTicks, !frame.Pixels.IsEmpty);
                    if (range.Count == 0)
                        throw new InvalidDataException();
                    Add(new Entry(file.FullName, file.Length, range));
                    return;
                }
                catch (FileNotFoundException) { return; }
                catch (Exception error) when (error is InvalidDataException or EndOfStreamException or OpenCvSharp.OpenCVException)
                {
                    // Incomplete or corrupt. Only account for a successful removal.
                }
            }
            file.Delete();
            Damaged(now);
        }

        private void Add(Entry item)
        {
            groups.Add(item);
            if (item.Range.FirstImage != 0)
            {
                starts.Add(item);
                ends.Add(item);
            }
            bytes += item.Size;
        }

        private void Remove(Entry item)
        {
            groups.Remove(item);
            starts.Remove(item);
            ends.Remove(item);
            bytes -= item.Size;
            HistoryRange range = item.Range;
            stats = stats with { Removed = stats.Removed.Add(range.First, range.Last, range.Count) };
            dirty = true;
        }

        internal void Maintain(long limit, long cutoff, bool clear = false)
        {
            while (groups.Count != 0 && (clear || groups.Min.Range.First < cutoff || bytes + Reserve > limit))
            {
                Entry item = groups.Min;
                File.Delete(item.Path);
                Remove(item);
            }
            if (clear)
            {
                File.Delete(summary);
                stats = default;
                dirty = false;
            }
            Save();
        }

        internal string Publish(BoardFrameGroup group, HistoryKey key, long limit, long cutoff, Func<bool> cancelled)
        {
            if (group.Size + Reserve > limit || group.Range.First < cutoff)
                return "limit";
            if (cancelled())
                return "retired";
            string volume = Path.GetPathRoot(Path.GetFullPath(directory));
            if (volume.Length == 3 && new DriveInfo(volume).AvailableFreeSpace < group.Size + Reserve)
                return "space";
            // Expiry and an explicit reduction stand even if the new group fails.
            Maintain(limit, cutoff);
            string path = Path.Combine(directory, key.FileName);
            string staging = path + ".part";
            bool created = false, moved = false, sealedGroup = false;
            List<(Entry File, byte[] Bytes)> displaced = null;
            try
            {
                using Stream output = create(staging);
                created = true;
                // Reserve only the name. A crash here cannot expose an unconfirmed image.
                move(staging, path);
                moved = true;
                if (cancelled())
                    return "retired";
                long required = bytes + Reserve + group.Size - limit;
                if (required > 0)
                {
                    // Already within the limit, so at most one new group plus one last
                    // victim of overshoot (<128 MiB) can need temporary rollback storage.
                    displaced = new();
                    foreach (Entry item in groups)
                    {
                        if (cancelled())
                            return "retired";
                        byte[] saved = ReadForReplacement(item);
                        File.Delete(item.Path);
                        displaced.Add((item, saved));
                        required -= item.Size;
                        if (required <= 0)
                            break;
                    }
                }
                if (cancelled() || !group.WriteTo(output, cancelled))
                    return "retired";
                output.Flush();
                sealedGroup = true;
            }
            finally
            {
                if (created && !sealedGroup)
                {
                    File.Delete(moved ? path : staging);
                    if (displaced != null)
                    {
                        Exception failure = null;
                        foreach (var item in displaced)
                        {
                            try { Restore(item.File, item.Bytes); }
                            catch (Exception error) when (Recoverable(error))
                            {
                                Remove(item.File);
                                failure ??= error;
                            }
                        }
                        if (failure != null)
                            throw new IOException("History restoration failed", failure);
                    }
                }
            }
            if (displaced != null)
                foreach (var item in displaced)
                    Remove(item.File);
            Add(new Entry(path, group.Size, group.Range));
            return null;
        }

        private static byte[] ReadForReplacement(Entry item)
        {
            using FileStream input = new(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length != item.Size)
                throw new IOException();
            byte[] saved = GC.AllocateUninitializedArray<byte>((int)item.Size);
            input.ReadExactly(saved);
            return saved;
        }

        private static void Restore(Entry item, byte[] bytes)
        {
            string part = item.Path + ".part";
            FileStream output = new(part, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output)
                    output.Write(bytes);
                File.Move(part, item.Path);
            }
            finally
            {
                File.Delete(part);
            }
        }

        internal void Merge(HistoryGap failed, HistoryGap dropped)
        {
            if (failed.Count == 0 && dropped.Count == 0)
                return;
            stats = stats with
            {
                Failed = stats.Failed.Add(failed.First, failed.Last, failed.Count),
                Dropped = stats.Dropped.Add(dropped.First, dropped.Last, dropped.Count)
            };
            dirty = true;
        }

        private void Damaged(long now)
        {
            stats = stats with { Damaged = stats.Damaged.Add(now, now) };
            dirty = true;
        }

        private void LoadSummary(long now)
        {
            File.Delete(summary + ".part");
            if (!File.Exists(summary))
                return;
            if ((File.GetAttributes(summary) & FileAttributes.ReparsePoint) != 0)
                throw new IOException();
            using BinaryReader input = new(File.OpenRead(summary));
            if (input.BaseStream.Length != SummaryBytes)
            {
                Damaged(now);
                return;
            }
            HistoryGap Gap() => new(input.ReadInt64(), input.ReadInt64(), input.ReadInt64());
            stats = new(Gap(), Gap(), Gap(), Gap());
        }

        internal void Save()
        {
            if (!dirty)
                return;
            string part = summary + ".part";
            try
            {
                using (BinaryWriter output = new(File.Open(part, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                {
                    void Gap(HistoryGap gap)
                    {
                        output.Write(gap.Count);
                        output.Write(gap.First);
                        output.Write(gap.Last);
                    }
                    Gap(stats.Failed);
                    Gap(stats.Dropped);
                    Gap(stats.Removed);
                    Gap(stats.Damaged);
                }
                File.Move(part, summary, true);
                dirty = false;
            }
            finally
            {
                File.Delete(part);
            }
        }

        public void Dispose()
        {
            recovery?.Dispose();
            recovery = null;
            retry = null;
            lease?.Dispose();
            lease = null;
        }
    }
}
