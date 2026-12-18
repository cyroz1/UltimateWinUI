using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;

namespace UltimateWinUI.Services;

/// <summary>
/// In-app log. PowerShell output lands here instead of a console window;
/// the same lines are appended to a log file in the data dir.
/// </summary>
public sealed class LogService
{
    private const int MaxLinesInMemory = 2000;
    private const int RetentionDays = 30;
    private readonly DispatcherQueue? _dispatcher;
    private readonly string _logDir;
    private readonly ConcurrentQueue<string> _pendingUiLines = new();
    // Each line travels with the file its timestamp belongs in, so a
    // session that runs past midnight does not keep appending to
    // yesterday's file, and lines queued just before midnight do not
    // land in today's.
    private readonly ConcurrentQueue<(string File, string Line)> _pendingFileLines = new();
    // Serializes the background flusher against the synchronous flush on
    // process exit, so the two cannot interleave appends or drain the
    // same lines twice.
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private int _uiFlushScheduled;
    private int _fileFlushScheduled;

    public ObservableCollection<string> Lines { get; } = new();

    public LogService()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _logDir = Path.Combine(CatalogService.DataDir, "logs");
        Directory.CreateDirectory(_logDir);
        PruneOldLogs();

        // The app has no window-closed hook this service can reach, and
        // the background flusher batches on a 50 ms delay, so without
        // this the last lines of a session (often the interesting ones,
        // like a script's final error) could still be sitting in the
        // queue when the process goes away. ProcessExit is best effort:
        // it does not run on a hard kill or a power loss.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => FlushPendingSync();

        // Settings and state load before this service exists, so any
        // persistence problem they hit was buffered. Replay it now that
        // there is a log to put it in.
        PersistenceLog.RegisterSink(Write);
    }

    /// <summary>Today's log file. The Logs page opens its folder.</summary>
    public string LogFilePath => FileFor(DateTime.Now);

    private string FileFor(DateTime when) => Path.Combine(_logDir, $"app-{when:yyyyMMdd}.log");

    public void Write(string message)
    {
        var now = DateTime.Now;
        var line = $"[{now:HH:mm:ss}] {message}";
        QueueFileWrite(FileFor(now), line);

        if (_dispatcher == null || _dispatcher.HasThreadAccess)
            Append(line);
        else
            QueueUiAppend(line);
    }

    private void PruneOldLogs()
    {
        // One file per day, kept for 30 days. Script output can be long
        // and the logs carry full paths, so they should not accumulate
        // forever. The date comes from the file name rather than the
        // modification time, and files that do not match the pattern are
        // left alone, since they are not ours to delete.
        var cutoff = DateTime.Now.Date.AddDays(-RetentionDays);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_logDir, "app-*.log"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length != 12 ||
                    !DateTime.TryParseExact(name[4..], "yyyyMMdd", CultureInfo.InvariantCulture,
                                            DateTimeStyles.None, out var date))
                    continue;
                if (date >= cutoff) continue;
                try { File.Delete(file); } catch { /* locked or already gone; next launch retries */ }
            }
        }
        catch { /* retention must not stop the app from starting */ }
    }

    private void QueueFileWrite(string file, string line)
    {
        _pendingFileLines.Enqueue((file, line));
        if (Interlocked.Exchange(ref _fileFlushScheduled, 1) == 0)
            _ = Task.Run(FlushFileLinesAsync);
    }

    /// <summary>
    /// Drains the queue into one block of text per file, in the order the
    /// lines arrived. Callers hold <see cref="_fileLock"/>.
    /// </summary>
    private List<(string File, string Text)> DrainFileLines()
    {
        var batches = new List<(string File, string Text)>();
        StringBuilder? current = null;
        string? currentFile = null;
        while (_pendingFileLines.TryDequeue(out var entry))
        {
            if (entry.File != currentFile)
            {
                if (current is { Length: > 0 }) batches.Add((currentFile!, current.ToString()));
                currentFile = entry.File;
                current = new StringBuilder();
            }
            current!.AppendLine(entry.Line);
        }
        if (current is { Length: > 0 }) batches.Add((currentFile!, current.ToString()));
        return batches;
    }

    private async Task FlushFileLinesAsync()
    {
        while (true)
        {
            // Give concurrent process-output callbacks a short window to join
            // the same file write instead of opening the log once per line.
            await Task.Delay(50).ConfigureAwait(false);

            await _fileLock.WaitAsync().ConfigureAwait(false);
            try
            {
                foreach (var (file, text) in DrainFileLines())
                {
                    try { await File.AppendAllTextAsync(file, text).ConfigureAwait(false); }
                    catch { /* logging must not interrupt a running script */ }
                }
            }
            finally { _fileLock.Release(); }

            Interlocked.Exchange(ref _fileFlushScheduled, 0);
            if (_pendingFileLines.IsEmpty || Interlocked.Exchange(ref _fileFlushScheduled, 1) != 0)
                return;
        }
    }

    private void FlushPendingSync()
    {
        // Bounded wait: if the background flusher is mid-write it will
        // finish its batch quickly, and ProcessExit is not the place to
        // hang the shutdown on a stuck disk.
        if (!_fileLock.Wait(TimeSpan.FromSeconds(2))) return;
        try
        {
            foreach (var (file, text) in DrainFileLines())
            {
                try { File.AppendAllText(file, text); } catch { /* nothing left to report to */ }
            }
        }
        finally { _fileLock.Release(); }
    }

    private void QueueUiAppend(string line)
    {
        _pendingUiLines.Enqueue(line);
        if (Interlocked.Exchange(ref _uiFlushScheduled, 1) == 0 &&
            !_dispatcher!.TryEnqueue(FlushUiLines))
            Interlocked.Exchange(ref _uiFlushScheduled, 0);
    }

    private void FlushUiLines()
    {
        while (true)
        {
            while (_pendingUiLines.TryDequeue(out var line))
                Append(line);

            Interlocked.Exchange(ref _uiFlushScheduled, 0);
            if (_pendingUiLines.IsEmpty || Interlocked.Exchange(ref _uiFlushScheduled, 1) != 0)
                return;
        }
    }

    private void Append(string line)
    {
        Lines.Add(line);
        while (Lines.Count > MaxLinesInMemory)
            Lines.RemoveAt(0);
    }

    public void Clear() => Lines.Clear();
}
