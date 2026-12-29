using System.Collections.Concurrent;
using System.Text;

namespace CX.Framework;

/// <summary>A text file beside cx.log appended across launches, for lines worth keeping longer than cx.log's parts hold
/// a busy session. <see cref="Write"/> only queues: a background thread writes and flushes, so no caller waits on the
/// disk. Past its cap at a launch's first line the file moves to <c>name.1.log</c>, over the last one; a held file is
/// appended to as it is.</summary>
internal sealed class KeptLog(string name, long cap)
{
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _writer;
    private volatile string? _failed;
    private int _told;

    /// <summary>The file's full path, in the log folder as it stands now.</summary>
    internal string FullPath => Path.Combine(UserFolders.Logs, name);

    /// <summary>Queue one line, stamped now with the local time as cx.log stamps its own. Null, or once, why the file
    /// failed, after which lines are dropped. Any thread; it never touches the disk.</summary>
    internal string? Write(string line)
    {
        if (_failed is { } why) return Interlocked.Exchange(ref _told, 1) == 0 ? why : null;
        _queue.Enqueue($"{DateTime.Now:O} {line}");
        if (Volatile.Read(ref _writer) == null)
        {
            var t = new Thread(Drain) { IsBackground = true, Name = "cx-keptlog" };
            if (Interlocked.CompareExchange(ref _writer, t, null) == null)
            {
                try { t.Start(); }
                catch (Exception e) { _failed = e.Message; }
            }
        }
        _wake.Set();
        return null;
    }

    /// <summary>The writer: every queued line, then one flush, each time it is woken; the first failure ends it.</summary>
    private void Drain()
    {
        Affinity.ClearThis();
        StreamWriter? file = null;
        try
        {
            while (true)
            {
                _wake.WaitOne();
                while (_queue.TryDequeue(out string? line))
                {
                    file ??= Open(FullPath);
                    file.WriteLine(line);
                }
                file?.Flush();
            }
        }
        catch (Exception e)
        {
            _failed = e.Message;
            try { file?.Dispose(); }
            catch (Exception) { }
        }
    }

    /// <summary>The file opened to append, a full one moved aside first; shared, so a reader can follow it in play.</summary>
    private StreamWriter Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > cap) File.Move(path, Path.ChangeExtension(path, ".1.log"), overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // held by a reader: append as it is
        return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                                new UTF8Encoding(false)) { NewLine = "\n" };
    }
}
