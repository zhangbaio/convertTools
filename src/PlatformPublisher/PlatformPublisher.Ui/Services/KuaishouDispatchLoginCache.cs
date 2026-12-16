using PlatformPublisher.Kuaishou.Publishing;

namespace PlatformPublisher.Desktop.Services;

internal sealed class KuaishouDispatchLoginCache
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Account, string Edition), Entry> _entries = new();
    private long _generation;
    private long _observationClock;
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
                NotifyChanged();
                entry = new(file, ++_generation, state, Revision: NextObservation());
                _entries[key] = entry;
            }
            return new(key, entry.File, entry.Generation, entry.State, entry.CheckedAt, entry.ConfirmedAt, entry.Failures,
                NextObservation(), entry.Revision);
        }
    }

    public void Observe(Snapshot snapshot, KuaishouDispatchLoginState state)
    {
        if (!snapshot.File.Equals(FileStamp.Read(snapshot.File.Path)))
            return;
        lock (_gate)
        {
            if (!_entries.TryGetValue(snapshot.Key, out var entry) || entry.Generation != snapshot.Generation ||
                snapshot.Order < entry.LastOrder)
                return;

            var now = DateTimeOffset.UtcNow;
            var uncertain = state == KuaishouDispatchLoginState.Unknown;
            var observed = uncertain
                ? entry with { CheckedAt = now, Failures = entry.Failures + 1 }
                : entry with { State = state, CheckedAt = now, ConfirmedAt = now, Failures = 0 };
            _entries[snapshot.Key] = observed with { LastOrder = snapshot.Order, Revision = NextObservation() };
            NotifyChanged();
        }
    }

    internal event Action<string, string, string?>? AvatarAvailable;

    internal void OfferAvatar(string account, string userId, string? url) =>
        AvatarAvailable?.Invoke(account, userId, url);

    public Snapshot? ConfirmLogin(string account, string edition, KuaishouLoginResult login)
    {
        Snapshot? confirmed = null;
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
                        CheckedAt = now, ConfirmedAt = now, Failures = 0, Revision = NextObservation(),
                    };
                    NotifyChanged();
                    confirmed = Capture(account, edition, login.StatePath);
                }
            }
            if (login.Identity is { } identity) OfferAvatar(account, identity.UserId, identity.HeadUrl);
        }
        Invalidated?.Invoke(account, edition);
        return confirmed;
    }

    public void RejectQueueSession(Snapshot snapshot)
    {
        Observe(snapshot, KuaishouDispatchLoginState.Expired);
        Invalidated?.Invoke(snapshot.Key.Account, snapshot.Key.Edition);
    }

    public Snapshot MarkPending(string account, string edition, string? path, bool queueRunning = false)
    {
        lock (_gate)
        {
            var snapshot = Capture(account, edition, path);
            // Active queues own verification until QueueChanged schedules the post-run probe.
            // Capture still invalidates a replaced or deleted file.
            if (queueRunning) return snapshot;
            var entry = _entries[snapshot.Key];
            _entries[snapshot.Key] = entry with
            {
                Generation = ++_generation,
                State = KuaishouDispatchLoginState.Unknown,
                Failures = 0,
                Revision = NextObservation(),
            };
            NotifyChanged();
            return Capture(account, edition, path);
        }
    }

    private long NextObservation() =>
        _observationClock = Math.Max(_observationClock + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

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
        long Generation, KuaishouDispatchLoginState State, DateTimeOffset? CheckedAt, DateTimeOffset? ConfirmedAt, int Failures,
        long Order, long ReportRevision)
    {
        public bool Uncertain => Failures > 0;
        public string ReportState => Uncertain ? "pending" : State switch
        {
            KuaishouDispatchLoginState.Verified => "verified",
            KuaishouDispatchLoginState.Expired => "expired",
            _ => "pending",
        };
    }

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
        DateTimeOffset? CheckedAt = null, DateTimeOffset? ConfirmedAt = null, int Failures = 0, long LastOrder = 0, long Revision = 0);
}
