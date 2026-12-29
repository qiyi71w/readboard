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
            foreach (DecodedBoardFrame item in BoardFrameGroup.Read(path))
            {
                if (item.Session != Session || (first && item.Number != Frame))
                    throw new InvalidDataException();
                first = false;
                yield return item;
            }
        }
    }

    // One background owner per root. Readers never need the lease: an open file pins a whole group.
    internal sealed class BoardHistoryStore(string directory, Action<string, string> move) : IDisposable
    {
        private sealed record Entry(string Path, long Size, long First, long Last, int Count);
        private readonly SortedSet<Entry> groups = new(Comparer<Entry>.Create((a, b) =>
            a.First == b.First ? string.CompareOrdinal(a.Path, b.Path) : a.First.CompareTo(b.First)));
        private readonly SortedSet<Entry> ends = new(Comparer<Entry>.Create((a, b) =>
            a.Last == b.Last ? string.CompareOrdinal(a.Path, b.Path) : a.Last.CompareTo(b.Last)));
        private const int SummaryBytes = 4 * 3 * sizeof(long);
        private const int Reserve = 2 * SummaryBytes;
        private readonly string summary = Path.Combine(directory, "history-v1.bin");
        private FileStream lease;
        private long bytes;
        private HistoryStats stats;
        private bool dirty;
        internal HistoryStatus Status => new(bytes + (stats == default ? 0 : SummaryBytes),
            groups.Min?.First ?? 0, ends.Max?.Last ?? 0, stats);

        internal static bool Recoverable(Exception error) => error is IOException or InvalidDataException
            or UnauthorizedAccessException or OpenCvSharp.OpenCVException or System.Runtime.InteropServices.ExternalException;

        internal void Open(long now)
        {
            if (lease != null)
                return;
            DirectoryInfo root = Directory.CreateDirectory(directory);
            if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException();
            lease = new FileStream(Path.Combine(directory, "writer.lock"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            try
            {
                bytes = 0;
                groups.Clear();
                ends.Clear();
                stats = default;
                dirty = false;
                LoadSummary(now);
                foreach (FileInfo file in root.EnumerateFiles("rb-*"))
                {
                    bool part = file.Name.EndsWith(".part", StringComparison.Ordinal);
                    if (!HistoryKey.TryParse(part ? file.Name[..^5] : file.Name, out var key)
                        || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (part)
                    {
                        Damaged(now);
                        file.Delete();
                        continue;
                    }
                    try
                    {
                        long first = long.MaxValue, last = 0;
                        int count = 0;
                        foreach (var frame in key.Read(directory))
                        {
                            first = Math.Min(first, frame.UtcTicks);
                            last = Math.Max(last, frame.UtcTicks);
                            count++;
                        }
                        Add(new Entry(file.FullName, file.Length, first, last, count));
                    }
                    catch (Exception error) when (error is InvalidDataException or EndOfStreamException or OpenCvSharp.OpenCVException)
                    {
                        Damaged(now);
                        file.Delete();
                    }
                }
                Save();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Add(Entry item)
        {
            groups.Add(item);
            ends.Add(item);
            bytes += item.Size;
        }

        internal void Maintain(long limit, long cutoff, bool clear = false)
        {
            while (groups.Count != 0 && (clear || groups.Min.First < cutoff || bytes + Reserve > limit))
            {
                Entry item = groups.Min;
                File.Delete(item.Path);
                groups.Remove(item);
                ends.Remove(item);
                bytes -= item.Size;
                stats = stats with { Removed = stats.Removed.Add(item.First, item.Last, item.Count) };
                dirty = true;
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
            if (group.Size + Reserve > limit || group.FirstUtc < cutoff)
                return "limit";
            if (cancelled())
                return null;
            string volume = Path.GetPathRoot(Path.GetFullPath(directory));
            if (volume.Length == 3 && new DriveInfo(volume).AvailableFreeSpace < group.Size + Reserve)
                return "space";
            Maintain(limit - group.Size, cutoff);
            string path = Path.Combine(directory, key.FileName);
            if (BoardFrameRecording.Publish(group, path, move, cancelled))
                Add(new Entry(path, group.Size, group.FirstUtc, group.LastUtc, group.Count));
            return null;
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
            lease?.Dispose();
            lease = null;
        }
    }
}
