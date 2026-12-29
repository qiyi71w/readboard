using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace readboard
{
    internal sealed class RollingFileSink
    {
        private readonly string streamName;
        private readonly string root;
        private readonly string archiveDirectory;
        private readonly string activePath;
        private readonly ILoggingClock clock;
        private readonly ILoggingFileSystem fileSystem;
        private readonly object sync = new object();
        private volatile LoggingPersistenceHealth health;
        private volatile bool writerFault;
        private volatile bool cleanupFault;
        private long? tornAt;
        private bool opened;
        private DateTime day;

        public RollingFileSink(
            string streamName,
            string root,
            ILoggingClock clock,
            ILoggingFileSystem fileSystem,
            LoggingPersistenceHealth initialHealth)
        {
            this.streamName = streamName;
            this.root = root;
            this.clock = clock;
            this.fileSystem = fileSystem;
            health = initialHealth;
            archiveDirectory = root == null ? null : Path.Combine(root, LoggingStreams.ArchiveDirectoryName);
            activePath = root == null ? null : Path.Combine(root, streamName + ".log");
        }

        public LoggingPersistenceHealth Health => cleanupFault && health == LoggingPersistenceHealth.Healthy
            ? LoggingPersistenceHealth.Degraded : health;
        public bool HasWriterFault => writerFault || cleanupFault;

        public void Cleanup()
        {
            if (activePath == null)
                return;
            lock (sync)
                cleanupFault = !CleanupArchivesLocked();
        }

        public bool TryWriteBatch(string line, out int committedLines)
        {
            committedLines = 0;
            if (activePath == null || string.IsNullOrEmpty(line))
                return false;
            lock (sync)
            {
                try
                {
                    DateTime today = clock.UtcNow.ToLocalTime().Date;
                    if (!opened && fileSystem.FileExists(activePath))
                    {
                        if (fileSystem.StartsWith(activePath, "{\"projection\":1,"u8))
                        {
                            if (!TryRollLocked())
                                return Fault();
                        }
                        else if (!fileSystem.TryMove(activePath, Path.Combine(root, "history",
                            streamName + "." + Guid.NewGuid().ToString("N") + ".log")))
                            return Fault();
                    }
                    opened = true;
                    if (tornAt.HasValue)
                    {
                        if (!fileSystem.TryTruncate(activePath, tornAt.Value))
                            return Fault();
                        tornAt = null;
                    }
                    byte[] payload = Encoding.UTF8.GetBytes(line + "\n");
                    long before = fileSystem.GetLength(activePath);
                    if (day != today || before + payload.Length > LoggingLimits.RollBytes)
                    {
                        if (!TryRollLocked())
                            return Fault();
                        before = 0;
                    }
                    day = today;
                    if (!fileSystem.TryAppend(activePath, payload))
                    {
                        // An append may have committed several complete JSONL records before failing.
                        int written = (int)Math.Clamp(fileSystem.GetLength(activePath) - before, 0, payload.Length);
                        int complete = payload.AsSpan(0, written).LastIndexOf((byte)'\n') + 1;
                        committedLines = payload.AsSpan(0, complete).Count((byte)'\n');
                        if (written != complete && !fileSystem.TryTruncate(activePath, before + complete))
                            tornAt = before + complete;
                        return Fault();
                    }
                    if (health == LoggingPersistenceHealth.Unavailable)
                    {
                        health = LoggingPersistenceHealth.Healthy;
                        writerFault = false;
                    }
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return Fault();
                }
            }
        }

        private bool Fault()
        {
            MarkUnavailableLocked();
            return false;
        }

        private bool TryRollLocked()
        {
            if (!fileSystem.FileExists(activePath) && fileSystem.GetLength(activePath) <= 0)
                return true;
            if (!fileSystem.TryCreateDirectory(archiveDirectory))
            {
                MarkDegradedLocked();
                return false;
            }

            string stamp = clock.UtcNow.ToUniversalTime().ToString(
                "yyyyMMddTHHmmssZ",
                CultureInfo.InvariantCulture);
            // Reserve a numeric suffix range compatible with the V1 archive parser.
            int suffix = 1000000000;
            string destination = Path.Combine(archiveDirectory, streamName + "." + stamp + "-1000000000.log.gz");
            while (fileSystem.FileExists(destination))
            {
                destination = Path.Combine(
                    archiveDirectory,
                    streamName + "." + stamp + "-" + suffix.ToString(CultureInfo.InvariantCulture) + ".log.gz");
                suffix++;
            }

            if (!fileSystem.TryCreateGzip(activePath, destination))
            {
                MarkDegradedLocked();
                return false;
            }

            if (!fileSystem.TryDelete(activePath) && !fileSystem.TryWriteAllBytes(activePath, new byte[0]))
            {
                MarkDegradedLocked();
                return false;
            }

            cleanupFault = !CleanupArchivesLocked();
            return true;
        }

        private bool CleanupArchivesLocked()
        {
            try
            {
                List<ArchiveEntry> archives;
                if (!TryListArchivesLocked(out archives))
                {
                    return false;
                }
                bool success = true;
                DateTime cutoff = clock.UtcNow.ToUniversalTime().AddDays(-LoggingLimits.RetentionDays);
                for (int i = archives.Count - 1; i >= 0; i--)
                {
                    if (archives[i].LastWriteUtc <= cutoff)
                    {
                        if (!fileSystem.TryDelete(archives[i].Path))
                        {
                            success = false;
                            continue;
                        }
                        archives.RemoveAt(i);
                    }
                }

                long total = fileSystem.GetLength(activePath);
                for (int i = 0; i < archives.Count; i++)
                    total += archives[i].Length;

                archives.Sort(CompareOldestFirst);
                int index = 0;
                while (total > LoggingLimits.ClassTotalBytes && index < archives.Count)
                {
                    if (!fileSystem.TryDelete(archives[index].Path))
                    {
                        success = false;
                        index++;
                        continue;
                    }
                    total -= archives[index].Length;
                    index++;
                }
                return success;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private bool TryListArchivesLocked(out List<ArchiveEntry> archives)
        {
            archives = new List<ArchiveEntry>();
            if (archiveDirectory == null)
                return true;

            IList<string> files;
            if (!fileSystem.TryListFiles(archiveDirectory, out files))
                return false;

            string prefix = streamName + ".";
            for (int i = 0; i < files.Count; i++)
            {
                string path = files[i];
                string name = Path.GetFileName(path);
                if (name == null
                    || !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    || !name.EndsWith(".log.gz", StringComparison.OrdinalIgnoreCase)
                    || name.Length != prefix.Length + 34
                    || !int.TryParse(name.AsSpan(prefix.Length + 17, 10), NumberStyles.None,
                        CultureInfo.InvariantCulture, out int generation) || generation < 1000000000)
                {
                    continue;
                }

                archives.Add(new ArchiveEntry
                {
                    Path = path,
                    Length = fileSystem.GetLength(path),
                    LastWriteUtc = fileSystem.GetLastWriteUtc(path)
                });
            }
            return true;
        }

        private static int CompareOldestFirst(ArchiveEntry left, ArchiveEntry right)
        {
            int byTime = left.LastWriteUtc.CompareTo(right.LastWriteUtc);
            if (byTime != 0)
                return byTime;
            return string.Compare(left.Path, right.Path, StringComparison.OrdinalIgnoreCase);
        }

        private void MarkDegradedLocked()
        {
            writerFault = true;
            if (health == LoggingPersistenceHealth.Healthy)
                health = LoggingPersistenceHealth.Degraded;
        }

        private void MarkUnavailableLocked()
        {
            writerFault = true;
            health = LoggingPersistenceHealth.Unavailable;
        }

        private sealed class ArchiveEntry
        {
            public string Path { get; set; }
            public long Length { get; set; }
            public DateTime LastWriteUtc { get; set; }
        }
    }
}
