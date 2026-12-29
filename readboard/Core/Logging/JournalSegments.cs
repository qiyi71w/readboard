using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace readboard
{
    internal sealed class JournalSegments
    {
        private readonly string directory;
        private readonly long run;
        private readonly string stream;
        private readonly ILoggingClock clock;
        private readonly ILoggingFileSystem fs;
        private volatile LoggingPersistenceHealth health;
        private volatile bool sealFault;
        private volatile bool cleanupFault;
        private DateTime cleanedOn;
        private string path;
        private DateTime day;
        private long length;
        private int index;
        private static readonly byte[] Seal = "null\n"u8.ToArray();

        internal JournalSegments(string root, long run, string stream, ILoggingClock clock, ILoggingFileSystem fs)
        {
            directory = Path.Combine(root, "journal-v1");
            this.run = run;
            this.stream = stream;
            this.clock = clock;
            this.fs = fs;
        }

        internal LoggingPersistenceHealth Health => (sealFault || cleanupFault) && health == LoggingPersistenceHealth.Healthy
            ? LoggingPersistenceHealth.Degraded : health;

        internal void MaintainIdle()
        {
            DateTime today = clock.UtcNow.ToLocalTime().Date;
            if (cleanedOn == today)
                return;
            if (path != null && day != today)
                Close();
            // An inactive trace still expires, but needs no space reserved for a new volume.
            cleanupFault = !Cleanup(false);
            cleanedOn = today;
        }

        internal int Write(ReadOnlySpan<byte> bytes)
        {
            DateTime today = clock.UtcNow.ToLocalTime().Date;
            if (path != null && (day != today || length + bytes.Length + Seal.Length > LoggingLimits.RollBytes))
                Close();
            if (path == null)
            {
                day = today;
                length = 0;
                if (!fs.TryCreateDirectory(directory) || !Cleanup(true))
                {
                    health = LoggingPersistenceHealth.Unavailable;
                    return 0;
                }
                cleanupFault = false;
                cleanedOn = today;
                do
                {
                    path = Path.Combine(directory, FormattableString.Invariant($"{stream}.{day:yyyy-MM-dd}.{run}.{++index}.jsonl"));
                } while (fs.FileExists(path) || fs.FileExists(path + ".gz"));
            }
            if (!fs.TryAppend(path, bytes))
            {
                // Never append after a torn line. Keep the prefix; the missing seal exposes the tail.
                long committed = fs.GetLength(path) - length;
                path = null;
                health = LoggingPersistenceHealth.Unavailable;
                return (int)Math.Clamp(committed, 0, bytes.Length);
            }
            length += bytes.Length;
            if (health == LoggingPersistenceHealth.Unavailable)
                health = LoggingPersistenceHealth.Healthy;
            return bytes.Length;
        }

        internal void Close()
        {
            if (path == null)
                return;
            string prior = path;
            path = null;
            string temp = prior + ".part";
            sealFault = !fs.TryAppend(prior, Seal) || !fs.TryCreateGzip(prior, temp)
                || !fs.TryMove(temp, prior + ".gz") || !fs.TryDelete(prior);
            if (sealFault)
                fs.TryDelete(temp);
        }

        // Reserve room for an entire active volume so the hot append path never scans history.
        private bool Cleanup(bool reserveVolume)
        {
            if (!fs.TryListFiles(directory, out var files))
                return false;
            var entries = new List<(string Path, DateTime Last, long Size)>();
            long total = reserveVolume ? LoggingLimits.RollBytes : 0;
            foreach (string file in files)
            {
                string[] parts = Path.GetFileName(file).Split('.');
                if (parts.Length is not (5 or 6) || parts[0] != stream || parts[4] != "jsonl"
                    || (parts.Length == 6 && parts[5] is not ("gz" or "part"))
                    || !DateTime.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
                    || !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    continue;
                long size = fs.GetLength(file);
                entries.Add((file, fs.GetLastWriteUtc(file), size));
                total += size;
            }
            DateTime cutoff = clock.UtcNow.AddDays(-LoggingLimits.RetentionDays);
            entries.Sort((a, b) => a.Last.CompareTo(b.Last));
            foreach (var entry in entries)
            {
                if (entry.Last > cutoff && (!reserveVolume || total <= LoggingLimits.ClassTotalBytes))
                    break;
                if (!fs.TryDelete(entry.Path))
                    return false;
                total -= entry.Size;
            }
            return true;
        }
    }
}
