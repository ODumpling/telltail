using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using TellTail.Core.Events;

namespace TellTail.Agent.Inputs;

/// <summary>
/// Tails the files matching an input's <c>Paths</c>, following rotation, with a checkpoint per file.
/// </summary>
/// <remarks>
/// <para>
/// Files are told apart by identity (<see cref="FileIdentity"/>: volume and file id, or device and inode), not by name: a
/// file renamed away (rotation) is read to its end and closed a few seconds after it stops growing, while a new file at the
/// old name is read from its start. A file that gets shorter than what was read (copy-truncate rotation) is read again
/// from its start. A checkpoint also keeps a hash of the file's first bytes (up to 1 KiB): when a file with a remembered
/// identity starts differently (the id was reused for a new file, or the file was truncated and has grown past where it
/// was read before the agent looked), it is read from its start.
/// </para>
/// <para>
/// Every <c>PollInterval</c> the globs are matched again: a path whose size and write time are as when it was last opened
/// is the same file, so it isn't opened again (and a file closed for being idle stays closed until it changes); a changed
/// path is opened to learn its identity. Between those scans, file system change notifications read on in the files
/// already open, and open the matching paths they name that aren't (a new file, or one closed for being idle). Before
/// reading new bytes, a file's start is checked against its checkpoint's hash (and again before the hash is extended to
/// cover more), so a file truncated and written again past where it was read is read again from its start. Each read
/// hands the events to the buffer and only then saves the checkpoints (<c>files.json</c>,
/// replaced atomically, and only when one moved): events can be sent twice after a crash, never lost (at-least-once). An
/// event still waiting for more lines, and a last line without its newline, aren't checkpointed: they are read again after
/// a restart. Files are opened sharing read, write and delete, so writers and rotation are never blocked; files not
/// growing for 5 minutes are closed until they change.
/// </para>
/// </remarks>
internal sealed partial class FileInput : IDisposable
{
    public const string StateFileName = "files.json";

    /// <summary>How long a file renamed away or deleted is read after it last grew.</summary>
    public static readonly TimeSpan GoneGrace = TimeSpan.FromSeconds(5);

    /// <summary>A file that hasn't grown for this long is closed (and reopened when found grown).</summary>
    public static readonly TimeSpan IdleClose = TimeSpan.FromMinutes(5);

    /// <summary>Checkpoints of files not found for this long are forgotten.</summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(1);

    private const int FingerprintBytes = 1024;
    private const int MaxBatchEvents = 1_000;
    private const int MaxChunksPerPoll = 8;

    /// <summary>Paths noted from change notifications until the next pass, at most (beyond: found by the next scan).</summary>
    private const int MaxChangedPaths = 10_000;

    /// <summary>How long a change notification waits for more before files are read (a burst of writes is read once).</summary>
    private static readonly TimeSpan WakeDelay = TimeSpan.FromMilliseconds(50);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly InputContext _context;
    private readonly TailSettings _settings;
    private readonly List<Glob> _globs;
    private readonly List<Func<string, bool>> _exclude;
    private readonly Dictionary<string, FileTail> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KnownPath> _known = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly HashSet<string> _changedPaths = new(StringComparer.Ordinal);
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly bool _byIdentity = FileIdentity.Supported;
    private Checkpoints _state = new();
    private bool _dirty;

    public FileInput(InputContext context)
    {
        _context = context;
        _settings = TailSettings.From(context.Settings);
        _globs = context.Settings.Options.Paths.Select(p => Glob.Parse(p.Trim())!).ToList();
        _exclude = context.Settings.Options.Exclude.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Glob.Matcher(p.Trim())).ToList();
    }

    /// <summary>Checkpoints as saved.</summary>
    internal sealed class Checkpoints
    {
        /// <summary>The first scan is done: files found from now on are new, read from their start.</summary>
        public bool Initialized { get; set; }

        public Dictionary<string, Checkpoint> Files { get; set; } = new(StringComparer.Ordinal);
    }

    internal sealed class Checkpoint
    {
        public long Offset { get; set; }

        /// <summary>How many of the file's first bytes <see cref="Fingerprint"/> hashes.</summary>
        public int FingerprintBytes { get; set; }

        public string? Fingerprint { get; set; }

        public string? Path { get; set; }

        /// <summary>When the file was last found.</summary>
        public DateTimeOffset Seen { get; set; }
    }

    /// <summary>A matched path as last opened: the identity of the file there and its size and write time then.</summary>
    private readonly record struct KnownPath(string Id, long Length, DateTime Written);

    /// <summary>Scans (glob matches) so far.</summary>
    internal int Scans { get; private set; }

    /// <summary>Files opened by scans so far.</summary>
    internal int Opened { get; private set; }

    /// <summary>Checkpoint saves so far.</summary>
    internal int Saves { get; private set; }

    /// <summary>Files open now, by identity.</summary>
    internal IReadOnlyDictionary<string, FileTail> Open => _open;

    internal Checkpoints State => _state;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        Load();
        StartWatchers();
        var interval = _context.Settings.Options.PollInterval;
        DateTimeOffset? lastScan = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var now = _context.Time.GetUtcNow();
            var scan = lastScan is not { } last || now - last >= interval;
            if (scan)
            {
                lastScan = now;
            }

            bool more;
            try
            {
                more = await PollAsync(scan, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogPollFailed(_context.Logger, ex, _context.Name);
                more = false;
            }

            // Until the next scan is due, or a change notification (which reads on in the open files only).
            var wait = lastScan!.Value + interval - _context.Time.GetUtcNow();
            if (!more && wait > TimeSpan.Zero && await _changed.WaitAsync(wait, cancellationToken))
            {
                await Task.Delay(WakeDelay, _context.Time, cancellationToken);
            }
        }
    }

    /// <summary>Reads the saved checkpoints (a damaged file is set aside: files are then read from their checkpoint-less start).</summary>
    internal void Load()
    {
        var path = Path.Combine(_context.StateDirectory, StateFileName);
        var data = StateFile.Read(path);
        if (data is null)
        {
            return;
        }

        try
        {
            _state = JsonSerializer.Deserialize<Checkpoints>(data, Json) ?? new Checkpoints();
            _state.Files = new Dictionary<string, Checkpoint>(_state.Files, StringComparer.Ordinal);
        }
        catch (JsonException ex)
        {
            // Rather sent twice than skipped: every file is new to a damaged state.
            LogStateDamaged(_context.Logger, ex, _context.Name, path);
            _state = new Checkpoints { Initialized = true };
            _dirty = true;
        }
    }

    /// <summary>A pass with a scan (see <see cref="PollAsync(bool, CancellationToken)"/>).</summary>
    internal Task<bool> PollAsync(CancellationToken cancellationToken) => PollAsync(scan: true, cancellationToken);

    /// <summary>
    /// One pass: finds files (when <paramref name="scan"/>), reads what's new in the open ones, buffers the events and
    /// saves the checkpoints; true when a file had more to read than one pass reads (poll again at once).
    /// </summary>
    internal async Task<bool> PollAsync(bool scan, CancellationToken cancellationToken)
    {
        var now = _context.Time.GetUtcNow();
        var changed = TakeChangedPaths();
        if (scan)
        {
            Scan(now);
        }
        else
        {
            // Matching paths changes were noted for that aren't open: a new file, or one closed for being idle.
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in changed)
            {
                if (!(_known.TryGetValue(path, out var known) && _open.ContainsKey(known.Id)))
                {
                    Visit(path, now, found);
                }
            }
        }

        var output = new List<LogEvent>();
        var more = false;
        var done = new List<FileTail>();
        foreach (var tail in _open.Values.OrderBy(t => t.Path, StringComparer.Ordinal).ToList())
        {
            var atEnd = false;
            var chunk = 0;
            for (; chunk < MaxChunksPerPoll; chunk++)
            {
                int read;
                try
                {
                    if (chunk == 0 && !tail.Rewritten && tail.Length > tail.ReadPosition)
                    {
                        // New bytes: unless the file was truncated and written again past where it was read (copy-truncate).
                        tail.Rewritten = !StartsAsCheckpointed(tail.Id, tail.Handle);
                    }

                    read = tail.Rewritten ? -1 : tail.Read(output, now);
                }
                catch (IOException ex)
                {
                    LogReadFailed(_context.Logger, ex, _context.Name, tail.Path);
                    break;
                }

                if (read < 0)
                {
                    LogTruncated(_context.Logger, _context.Name, tail.Path);
                    tail.FlushAll(output, now);
                    await ShipAsync(output, cancellationToken);
                    tail.Restart();
                    Commit(now);
                    continue;
                }

                if (read == 0)
                {
                    atEnd = true;
                    break;
                }

                if (output.Count >= MaxBatchEvents)
                {
                    await ShipAsync(output, cancellationToken);
                }
            }

            more |= chunk == MaxChunksPerPoll;
            tail.FlushIdle(output, now);
            if (atEnd && tail.GoneSince is { } gone && now - (tail.LastGrowth > gone ? tail.LastGrowth : gone) >= GoneGrace)
            {
                tail.FlushAll(output, now);
                done.Add(tail);
            }
            else if (atEnd && tail.GoneSince is null && !tail.HasPending && now - tail.LastGrowth >= IdleClose)
            {
                done.Add(tail);
            }
        }

        await ShipAsync(output, cancellationToken);
        foreach (var tail in done)
        {
            _open.Remove(tail.Id);
            tail.Dispose();
        }

        // Found rewritten while checkpointing (see Commit): read it again at once.
        more |= _open.Values.Any(t => t.Rewritten);

        foreach (var (id, checkpoint) in _state.Files.ToList())
        {
            if (!_open.ContainsKey(id) && now - checkpoint.Seen > ForgetAfter)
            {
                _state.Files.Remove(id);
                _dirty = true;
            }
        }

        if (!_state.Initialized)
        {
            _state.Initialized = true;
            _dirty = true;
        }

        Save();
        return more;
    }

    public void Dispose()
    {
        foreach (var watcher in _watchers)
        {
            watcher.Dispose();
        }

        foreach (var tail in _open.Values)
        {
            tail.Dispose();
        }

        // _changed isn't disposed: that drops a pending wait without ever ending it (see EventBuffer.DisposeAsync).
        _open.Clear();
    }

    /// <summary>Buffers <paramref name="output"/> (then empties it) and moves every open file's checkpoint to what it emitted.</summary>
    private async Task ShipAsync(List<LogEvent> output, CancellationToken cancellationToken)
    {
        if (output.Count > 0)
        {
            await _context.ShipAsync(output, cancellationToken);
            output.Clear();
        }

        Commit(_context.Time.GetUtcNow());
    }

    private void Commit(DateTimeOffset now)
    {
        foreach (var tail in _open.Values)
        {
            if (!_state.Files.TryGetValue(tail.Id, out var checkpoint))
            {
                checkpoint = new Checkpoint { Seen = now, Path = tail.Path };
                _state.Files[tail.Id] = checkpoint;
                _dirty = true;
            }

            var wanted = (int)Math.Min(tail.EmittedOffset, FingerprintBytes);
            if (wanted > checkpoint.FingerprintBytes && !tail.Rewritten && !StartsAsCheckpointed(tail.Id, tail.Handle))
            {
                // Truncated and written again since it was checked: what was read may be the new content's middle. The
                // checkpoint stays as it was (with the old fingerprint), and the file is read again from its start.
                tail.Rewritten = true;
            }

            if (tail.Rewritten)
            {
                continue;
            }

            if (checkpoint.Offset != tail.EmittedOffset)
            {
                checkpoint.Offset = tail.EmittedOffset;
                _dirty = true;
            }

            if (checkpoint.FingerprintBytes != wanted && Fingerprint(tail.Handle, wanted) is var fingerprint && (fingerprint is not null || wanted == 0))
            {
                (checkpoint.FingerprintBytes, checkpoint.Fingerprint) = (wanted, fingerprint);
                _dirty = true;
            }
        }
    }

    private void Save()
    {
        if (!_dirty)
        {
            return;
        }

        StateFile.Write(Path.Combine(_context.StateDirectory, StateFileName), JsonSerializer.SerializeToUtf8Bytes(_state, Json));
        _dirty = false;
        Saves++;
    }

    /// <summary>
    /// Finds the matching files: opens new and changed ones (see the remarks), notes where known ones are, marks open ones
    /// no longer found.
    /// </summary>
    private void Scan(DateTimeOffset now)
    {
        Scans++;
        var found = new HashSet<string>(StringComparer.Ordinal);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in _globs.SelectMany(g => g.Files()).Distinct(StringComparer.Ordinal))
        {
            if (_exclude.Any(exclude => exclude(path)))
            {
                continue;
            }

            matched.Add(path);
            Visit(path, now, found);
        }

        foreach (var path in _known.Keys.Where(p => !matched.Contains(p)).ToList())
        {
            _known.Remove(path);
        }

        foreach (var tail in _open.Values)
        {
            if (!found.Contains(tail.Id))
            {
                tail.GoneSince ??= now;
            }
        }
    }

    /// <summary>
    /// A matching path: notes the file there as found in <paramref name="found"/> and opens it when it is new or changed (see
    /// the remarks).
    /// </summary>
    private void Visit(string path, DateTimeOffset now, HashSet<string> found)
    {
        var (exists, length, written) = Stat(path);
        if (!exists)
        {
            return;
        }

        if (_known.TryGetValue(path, out var known) && known.Length == length && known.Written == written)
        {
            // Unchanged since it was last opened: the same file.
            if (found.Add(known.Id))
            {
                Found(known.Id, path, now);
            }

            return;
        }

        SafeFileHandle handle;
        try
        {
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Opened++;
        }
        catch (FileNotFoundException)
        {
            return;
        }
        catch (DirectoryNotFoundException)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _known.Remove(path);
            if (_warned.Add(path))
            {
                LogOpenFailed(_context.Logger, _context.Name, path, ex.Message);
            }

            return;
        }

        var id = _byIdentity ? FileIdentity.Get(handle) : null;
        id ??= "path:" + path;
        _known[path] = new KnownPath(id, length, written);
        if (!found.Add(id))
        {
            // A second name of a file already found (a hard link).
            handle.Dispose();
            return;
        }

        _warned.Remove(path);
        Found(id, path, now);
        if (_open.TryGetValue(id, out var tail))
        {
            if (id.StartsWith("path:", StringComparison.Ordinal))
            {
                // No identities: always read whatever file is at the path now.
                tail.Reopen(handle);
            }
            else
            {
                // Changed: grown, or truncated and written again past where it was read (copy-truncate).
                tail.Rewritten |= !StartsAsCheckpointed(id, handle);
                handle.Dispose();
            }

            return;
        }

        try
        {
            var offset = StartOffset(id, handle, path);
            _open[id] = new FileTail(id, path, handle, offset, _settings) { LastGrowth = now };
        }
        catch (IOException ex)
        {
            handle.Dispose();
            _known.Remove(path);
            LogReadFailed(_context.Logger, ex, _context.Name, path);
        }
    }

    /// <summary>The file <paramref name="id"/> was found at <paramref name="path"/>.</summary>
    private void Found(string id, string path, DateTimeOffset now)
    {
        if (_state.Files.TryGetValue(id, out var seen))
        {
            seen.Seen = now;
            if (seen.Path != path)
            {
                seen.Path = path;
                _dirty = true;
            }
        }

        if (_open.TryGetValue(id, out var tail))
        {
            tail.Path = path;
            tail.GoneSince = null;
        }
    }

    /// <summary>A path's size and write time, without opening the file.</summary>
    private static (bool Exists, long Length, DateTime Written) Stat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (true, info.Length, info.LastWriteTimeUtc) : (false, 0, default);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Opening it tells more.
            return (true, -1, default);
        }
    }

    /// <summary>Whether the file starts as when its checkpoint was taken (true without a checkpoint).</summary>
    private bool StartsAsCheckpointed(string id, SafeFileHandle handle) =>
        !_state.Files.TryGetValue(id, out var checkpoint)
        || checkpoint.FingerprintBytes == 0
        || Fingerprint(handle, checkpoint.FingerprintBytes) == checkpoint.Fingerprint;

    /// <summary>Where to start reading a file just opened.</summary>
    private long StartOffset(string id, SafeFileHandle handle, string path)
    {
        var length = RandomAccess.GetLength(handle);
        if (_state.Files.TryGetValue(id, out var checkpoint))
        {
            if (checkpoint.Offset <= length && StartsAsCheckpointed(id, handle))
            {
                return checkpoint.Offset;
            }

            LogFileReplaced(_context.Logger, _context.Name, path);
            return 0;
        }

        return !_state.Initialized && _context.Settings.StartAtEnd ? length : 0;
    }

    /// <summary>Hash of the file's first <paramref name="bytes"/> bytes; null when it is shorter.</summary>
    private static string? Fingerprint(SafeFileHandle handle, int bytes)
    {
        if (bytes == 0)
        {
            return null;
        }

        var buffer = new byte[bytes];
        var read = 0;
        while (read < bytes)
        {
            var n = RandomAccess.Read(handle, buffer.AsSpan(read), read);
            if (n == 0)
            {
                return null;
            }

            read += n;
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer).AsSpan(0, 16));
    }

    /// <summary>One watcher per folder the globs list from, watching its subfolders when any glob listing from it goes below it.</summary>
    internal static IEnumerable<(string Root, bool Subfolders)> WatchRoots(IEnumerable<Glob> globs) =>
        globs.GroupBy(g => g.Root, StringComparer.Ordinal).Select(g => (g.Key, g.Any(glob => glob.Depth > 0)));

    private void StartWatchers()
    {
        foreach (var (root, subfolders) in WatchRoots(_globs))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = subfolders,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                watcher.Changed += (_, e) => Changed(e.FullPath);
                watcher.Created += (_, e) => Changed(e.FullPath);
                watcher.Renamed += (_, e) => Changed(e.FullPath);
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
            {
                // Polling alone still finds every change (e.g. past the inotify watch limit).
            }
        }
    }

    /// <summary>A change notification for <paramref name="path"/>: noted when it matches (for the next pass), and a pass woken.</summary>
    internal void Changed(string path)
    {
        if (_globs.Any(g => g.IsMatch(path)) && !_exclude.Any(exclude => exclude(path)))
        {
            lock (_changedPaths)
            {
                if (_changedPaths.Count < MaxChangedPaths)
                {
                    _changedPaths.Add(path);
                }
            }
        }

        Wake();
    }

    private List<string> TakeChangedPaths()
    {
        lock (_changedPaths)
        {
            var paths = _changedPaths.Order(StringComparer.Ordinal).ToList();
            _changedPaths.Clear();
            return paths;
        }
    }

    private void Wake()
    {
        try
        {
            if (_changed.CurrentCount == 0)
            {
                _changed.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
    }

    [LoggerMessage(LogLevel.Warning, "Input {Input}: can't open {Path}: {Error}")]
    private static partial void LogOpenFailed(ILogger logger, string input, string path, string error);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: reading {Path} failed")]
    private static partial void LogReadFailed(ILogger logger, Exception ex, string input, string path);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: a pass over the files failed")]
    private static partial void LogPollFailed(ILogger logger, Exception ex, string input);

    [LoggerMessage(LogLevel.Information, "Input {Input}: {Path} was truncated; reading it from its start")]
    private static partial void LogTruncated(ILogger logger, string input, string path);

    [LoggerMessage(LogLevel.Information, "Input {Input}: {Path} isn't the file checkpointed under its id; reading it from its start")]
    private static partial void LogFileReplaced(ILogger logger, string input, string path);

    [LoggerMessage(LogLevel.Warning, "Input {Input}: checkpoints in {Path} are damaged; reading every file from its start")]
    private static partial void LogStateDamaged(ILogger logger, Exception ex, string input, string path);
}
