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
            Dictionary<string, long>? checkpoint = null;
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

            return new TaskDirectory(path, lockFile, checkpoint ?? []);
        }
        catch
        {
            lockFile.Dispose();
            throw;
        }
    }

    // One "offset topic" line per restore topic. A file that does not parse is treated as no checkpoint.
    private static Dictionary<string, long>? ReadCheckpoint(string path)
    {
        var checkpoint = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(path))
        {
            int separator = line.IndexOf(' ', StringComparison.Ordinal);
            if (separator <= 0
                || !long.TryParse(line.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out long offset))
            {
                return null;
            }

            checkpoint[line[(separator + 1)..]] = offset;
        }

        return checkpoint;
    }
}

/// <summary>The locked directory of one task.</summary>
internal sealed class TaskDirectory(string path, FileStream lockFile, Dictionary<string, long> checkpoint)
{
    public const string LockFile = ".lock";
    public const string CheckpointFile = ".checkpoint";

    public string Path
    {
        get;
    } = path;

    /// <summary>The offset to resume restoring <paramref name="topic"/> from, or -1 to restore from the start.</summary>
    public long CheckpointOf(string topic)
    {
        return checkpoint.GetValueOrDefault(topic, -1);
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
        Close(checkpoint);
    }

    /// <summary>
    /// Releases the directory. Call after the stores are closed. A non-null <paramref name="offsets"/>
    /// records that the stores match their restore topics up to those offsets.
    /// </summary>
    public void Close(Dictionary<string, long>? offsets)
    {
        try
        {
            if (offsets is not null)
            {
                var lines = new List<string>(offsets.Count);
                foreach (KeyValuePair<string, long> entry in offsets)
                {
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"{entry.Value} {entry.Key}"));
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
