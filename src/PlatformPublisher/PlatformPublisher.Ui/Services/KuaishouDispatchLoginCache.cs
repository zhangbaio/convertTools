using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouDispatchLoginCache
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Account, string Edition), Entry> _entries = new();
    private long _generation;
    private int _revision;

    public int Revision => Volatile.Read(ref _revision);
    public event Action<string, string>? Invalidated;

    public KuaishouDispatchLoginState Read(string account, string edition, string? path) =>
        Capture(account, edition, path).State;

    public Snapshot Capture(string account, string edition, string? path)
    {
        var key = Key(account, edition);
        var file = FileStamp.Read(path);
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry) || !entry.File.Equals(file))
            {
                var state = file.Exists == false ? KuaishouDispatchLoginState.Expired : KuaishouDispatchLoginState.Unknown;
                if (entry is not null && entry.State != state)
                    NotifyChanged();
                entry = new(file, ++_generation, state);
                _entries[key] = entry;
            }
            return new(key, entry.File, entry.Generation, entry.State, entry.CheckedAt, entry.ConfirmedAt, entry.Uncertain);
        }
    }

    public void Observe(Snapshot snapshot, KuaishouDispatchLoginState state)
    {
        if (!snapshot.File.Equals(FileStamp.Read(snapshot.File.Path)))
            return;
        lock (_gate)
        {
            if (!_entries.TryGetValue(snapshot.Key, out var entry) || entry.Generation != snapshot.Generation)
                return;

            var now = DateTimeOffset.UtcNow;
            var uncertain = state == KuaishouDispatchLoginState.Unknown;
            _entries[snapshot.Key] = uncertain
                ? entry with { CheckedAt = now, Uncertain = true }
                : entry with { State = state, CheckedAt = now, ConfirmedAt = now, Uncertain = false };
            if (!uncertain && entry.State != state)
                NotifyChanged();
        }
    }

    internal bool NeedsProbe(Snapshot snapshot, DateTimeOffset now, TimeSpan interval)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(snapshot.Key, out var entry) && entry.Generation == snapshot.Generation &&
                   entry.File.Exists != false &&
                   (entry.CheckedAt is null || now - entry.CheckedAt.Value >= interval);
        }
    }

    public void ConfirmLogin(string account, string edition, KuaishouLoginResult login)
    {
        var snapshot = Capture(account, edition, login.StatePath);
        if (snapshot.File.Exists == true && snapshot.File.LastWriteUtc == login.SavedAtUtc)
        {
            lock (_gate)
            {
                if (_entries.TryGetValue(snapshot.Key, out var entry) && entry.Generation == snapshot.Generation)
                {
                    var now = DateTimeOffset.UtcNow;
                    _entries[snapshot.Key] = entry with
                    {
                        Generation = ++_generation, State = KuaishouDispatchLoginState.Verified,
                        CheckedAt = now, ConfirmedAt = now, Uncertain = false,
                    };
                    NotifyChanged();
                }
            }
        }
        Invalidated?.Invoke(account, edition);
    }

    public void Invalidate(string account, string edition)
    {
        lock (_gate)
        {
            _entries.Remove(Key(account, edition));
            NotifyChanged();
        }
        Invalidated?.Invoke(account, edition);
    }

    public void NotifyChanged() => Interlocked.Increment(ref _revision);

    private static (string, string) Key(string account, string edition) =>
        (account.Trim().ToUpperInvariant(), edition.Trim().ToUpperInvariant());

    internal readonly record struct Snapshot((string Account, string Edition) Key, FileStamp File,
        long Generation, KuaishouDispatchLoginState State, DateTimeOffset? CheckedAt, DateTimeOffset? ConfirmedAt, bool Uncertain);

    internal readonly record struct FileStamp(string? Path, DateTime LastWriteUtc, long Length, bool? Exists)
    {
        public static FileStamp Read(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new(null, default, 0, false);
            try
            {
                var file = new FileInfo(path);
                return new(file.FullName, file.LastWriteTimeUtc, file.Length, true);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(path, default, 0, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new(path, default, 0, null);
            }
        }
    }

    private sealed record Entry(FileStamp File, long Generation, KuaishouDispatchLoginState State,
        DateTimeOffset? CheckedAt = null, DateTimeOffset? ConfirmedAt = null, bool Uncertain = false);
}
