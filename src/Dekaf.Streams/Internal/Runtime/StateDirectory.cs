using System.Globalization;

namespace Dekaf.Streams.Internal.Runtime;

/// <summary>Lays out persistent state as <c>root/application/subtopology_partition/store</c>.</summary>
internal sealed class StateDirectory(string root, string applicationId)
{
    private static readonly TimeSpan s_lockTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan s_lockRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Locks a task's directory and takes its checkpoint. Without a checkpoint the directory holds state
    /// that may include uncommitted writes, so it is emptied and the task restores in full.
    /// </summary>
    public async ValueTask<TaskDirectory> OpenAsync(TaskId id, CancellationToken cancellationToken)
    {
        string path = Path.Combine(root, applicationId, id.ToString());
        Directory.CreateDirectory(path);

        // The previous owner releases the lock before it gives the task up, so waiting is short unless
        // another process on this machine still runs the task.
        string lockPath = Path.Combine(path, TaskDirectory.LockFile);
        DateTime deadline = DateTime.UtcNow + s_lockTimeout;
        FileStream lockFile;
        while (true)
        {
            try
            {
                lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(s_lockRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException exception)
            {
                throw new StreamsException(
                    $"State directory '{path}' is locked by another process. Two instances that run on one machine need separate state directories.",
                    exception);
            }
        }

        try
        {
            string checkpointPath = Path.Combine(path, TaskDirectory.CheckpointFile);
            Dictionary<string, (Guid TopicId, long Offset)>? checkpoint = null;
            if (File.Exists(checkpointPath))
            {
                checkpoint = ReadCheckpoint(checkpointPath);

                // Taken, not copied: from here until the next clean close the state is ahead of it.
                File.Delete(checkpointPath);
            }

            if (checkpoint is null)
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(path))
                {
                    if (Path.GetFileName(entry) == TaskDirectory.LockFile)
                    {
                        continue;
                    }

                    if (Directory.Exists(entry))
                    {
                        Directory.Delete(entry, recursive: true);
                    }
                    else
                    {
                        File.Delete(entry);
                    }
                }
            }

            long? checkpointTime = null;
            if (checkpoint is not null && checkpoint.Remove(TaskDirectory.CheckpointTimeKey, out (Guid TopicId, long Offset) time))
            {
                checkpointTime = time.Offset;
            }

            return new TaskDirectory(path, lockFile, checkpoint ?? []) { CheckpointTimeMs = checkpointTime };
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    // One "topic-id offset topic" line per restore topic, and one line with an empty id and the time in place of
    // an offset. A file that does not parse is treated as no checkpoint. That includes the "offset topic" lines of
    // earlier versions, which do not say which topic the state is from.
    private static Dictionary<string, (Guid TopicId, long Offset)>? ReadCheckpoint(string path)
    {
        var checkpoint = new Dictionary<string, (Guid TopicId, long Offset)>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(path))
        {
            // Topic last, so it is whatever follows the second space.
            string[] fields = line.Split(' ', 3);
            if (fields.Length != 3
                || !Guid.TryParseExact(fields[0], "D", out Guid topicId)
                || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
            {
                return null;
            }

            checkpoint[fields[2]] = (topicId, offset);
        }

        return checkpoint;
    }
}

/// <summary>The locked directory of one task.</summary>
internal sealed class TaskDirectory(
    string path,
    FileStream lockFile,
    Dictionary<string, (Guid TopicId, long Offset)> checkpoint)
{
    private readonly Dictionary<string, Guid> _topicIds = new(StringComparer.Ordinal);

    public const string LockFile = ".lock";
    public const string CheckpointFile = ".checkpoint";

    // Stored like the offset of a topic. A topic name cannot contain a space.
    public const string CheckpointTimeKey = "checkpoint time";

    public string Path
    {
        get;
    } = path;

    /// <summary>
    /// When the offsets of the checkpoint were read, in Unix milliseconds, or null when that is unknown. Set it
    /// before reading new offsets, so that the checkpoint never looks newer than it is.
    /// </summary>
    public long? CheckpointTimeMs
    {
        get; set;
    }

    /// <summary>
    /// The age of the checkpoint in milliseconds. It is <see cref="long.MaxValue"/> when the time is unknown or
    /// in the future, which happens when the clock was set back.
    /// </summary>
    public long CheckpointAgeMs(long nowMs)
    {
        return CheckpointTimeMs is { } time && time <= nowMs ? nowMs - time : long.MaxValue;
    }

    /// <summary>The offset to resume restoring <paramref name="topic"/> from, or -1 to restore from the start.</summary>
    public long CheckpointOf(string topic)
    {
        return checkpoint.TryGetValue(topic, out (Guid TopicId, long Offset) entry) ? entry.Offset : -1;
    }

    /// <summary>
    /// Sets the id <paramref name="topic"/> has now, which <see cref="Close"/> writes to the next checkpoint.
    /// Returns false when the current checkpoint is of another topic that had the same name. Call before the
    /// stores are restored, so a topic that is created again later does not match the state.
    /// </summary>
    public bool SetTopicId(string topic, Guid topicId)
    {
        _topicIds[topic] = topicId;
        return !checkpoint.TryGetValue(topic, out (Guid TopicId, long Offset) entry) || entry.TopicId == topicId;
    }

    /// <summary>
    /// Deletes the state of one store and forgets the checkpoint of its restore topic, so the store restores
    /// from the start. Call before the stores are opened.
    /// </summary>
    public void Discard(string store, string restoreTopic)
    {
        checkpoint.Remove(restoreTopic);
        string storePath = System.IO.Path.Combine(Path, store);
        if (Directory.Exists(storePath))
        {
            Directory.Delete(storePath, recursive: true);
        }
    }

    /// <summary>
    /// Releases a directory whose stores were never opened and puts its checkpoint back. A discarded store has
    /// no entry in it.
    /// </summary>
    public void CloseUnopened()
    {
        Release(checkpoint);
    }

    /// <summary>
    /// Releases the directory. Call after the stores are closed. A non-null <paramref name="offsets"/>
    /// records that the stores match their restore topics up to those offsets. Each of those topics needs an
    /// id from <see cref="SetTopicId"/>.
    /// </summary>
    public void Close(Dictionary<string, long>? offsets)
    {
        Dictionary<string, (Guid TopicId, long Offset)>? next = null;
        try
        {
            if (offsets is not null)
            {
                var entries = new Dictionary<string, (Guid TopicId, long Offset)>(offsets.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, long> entry in offsets)
                {
                    entries.Add(entry.Key, (_topicIds[entry.Key], entry.Value));
                }

                next = entries;
            }
        }
        finally
        {
            Release(next);
        }
    }

    private void Release(Dictionary<string, (Guid TopicId, long Offset)>? next)
    {
        try
        {
            if (next is not null)
            {
                var lines = new List<string>(next.Count + 1);
                foreach (KeyValuePair<string, (Guid TopicId, long Offset)> entry in next)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{entry.Value.TopicId:D} {entry.Value.Offset} {entry.Key}"));
                }

                if (CheckpointTimeMs is { } time)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{Guid.Empty:D} {time} {CheckpointTimeKey}"));
                }

                // Written beside the target and renamed, so a crash never leaves half a checkpoint.
                string target = System.IO.Path.Combine(Path, CheckpointFile);
                string temporary = target + ".tmp";
                File.WriteAllLines(temporary, lines);
                File.Move(temporary, target, overwrite: true);
            }
        }
        finally
        {
            lockFile.Dispose();
        }
    }
}
