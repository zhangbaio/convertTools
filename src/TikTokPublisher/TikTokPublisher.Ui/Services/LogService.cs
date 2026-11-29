using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Avalonia.Media;
using TikTokPublisher.Core.Queue;
using TikTokPublisher.Core.Services;
using TikTokPublisher.Ui.ViewModels;

namespace TikTokPublisher.Ui.Services;

public sealed class LogEntry
{
    public string Text { get; init; } = "";
    public string Level { get; init; } = "info";
    public string ProjectName { get; init; } = "";
    public string ProjectPath { get; init; } = "";
    public string? AccountId { get; init; }
    public DateTime CreatedAt { get; init; } = DateTime.Now;
    public IBrush Foreground => LogService.BrushForLevel(Level);
}

public sealed class LogProjectItem
{
    private static readonly IBrush SuccessForeground = new SolidColorBrush(Color.Parse("#047857"));
    private static readonly IBrush SuccessBackground = new SolidColorBrush(Color.Parse("#E8F7ED"));
    private static readonly IBrush FailedForeground = new SolidColorBrush(Color.Parse("#B42318"));
    private static readonly IBrush FailedBackground = new SolidColorBrush(Color.Parse("#FFE3E3"));
    private static readonly IBrush RunningForeground = new SolidColorBrush(Color.Parse("#075BC7"));
    private static readonly IBrush RunningBackground = new SolidColorBrush(Color.Parse("#DDEBFF"));
    private static readonly IBrush WaitingForeground = new SolidColorBrush(Color.Parse("#8A4B00"));
    private static readonly IBrush WaitingBackground = new SolidColorBrush(Color.Parse("#FFF2CC"));

    public string Title { get; init; } = "";
    public string ProjectPath { get; init; } = "";
    public string? AccountId { get; init; }
    public string StatusTone { get; init; } = "none";
    public string LastError { get; init; } = "";
    public IBrush Foreground => StatusTone switch
    {
        "ok" => SuccessForeground,
        "failed" => FailedForeground,
        "running" => RunningForeground,
        "waiting" => WaitingForeground,
        _ => Brushes.Black,
    };
    public IBrush Background => StatusTone switch
    {
        "ok" => SuccessBackground,
        "failed" => FailedBackground,
        "running" => RunningBackground,
        "waiting" => WaitingBackground,
        _ => Brushes.Transparent,
    };
}

public sealed class LogService
{
    private const int MaxEntries = 5000;
    private const int MaxRendered = 1200;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(TikTokExecutionHistoryService.DefaultRetentionDays);
    private static readonly Regex HeaderRegex = new(
        @"^\[(?<time>[^\]]+)\]\s*(?<level>\w+)\s*(?:\[(?<project>[^\]]+)\])?\s*(?<rest>.*)$",
        RegexOptions.Compiled);

    private readonly List<LogEntry> _entries = new();
    private Dictionary<string, string> _nameIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _changedScheduled;
    private string _selectedProjectPath = "";
    private bool _problemsOnly;
    private string? _accountId;
    private bool _scopeConfigured;
    private (LogEntry Entry, string Reason)? _selectedFailure;

    public IReadOnlyList<LogProjectItem> Projects { get; private set; } = [];
    public ObservableCollection<LogEntry> RenderedEntries { get; } = new();

    public string WorkspaceLabel { get; private set; } = "TikTok队列工作目录：未选择";
    public string SummaryText { get; private set; } =
        "项目数：0 | 运行中：0 | 下载中：0 | 上传已完成：0 | 待后续：0 | 失败：0 | 已完成：0";

    public bool IsRunning { get; private set; }
    public string SelectedProjectPath
    {
        get => _selectedProjectPath;
        set
        {
            var normalized = NormalizeProjectPath(value);
            if (string.Equals(_selectedProjectPath, normalized, StringComparison.OrdinalIgnoreCase))
                return;

            _selectedProjectPath = normalized;
            UpdateSelectedFailure();
            RefreshRendered();
            ScheduleChanged();
        }
    }

    public bool AutoFollowActiveProject { get; set; } = true;
    public bool ProblemsOnly
    {
        get => _problemsOnly;
        set
        {
            if (_problemsOnly == value)
                return;

            _problemsOnly = value;
            RefreshRendered();
            ScheduleChanged();
        }
    }

    public event Action? Changed;

    public void SetAccountScope(string? accountId)
    {
        if (_scopeConfigured && string.Equals(_accountId, accountId, StringComparison.OrdinalIgnoreCase))
            return;
        _scopeConfigured = true;
        _accountId = accountId;
        _selectedProjectPath = "";
        _selectedFailure = null;
        RefreshRendered();
        ScheduleChanged();
    }

    public void Append(string text, string? accountId = null, string? projectPath = null)
    {
        var line = (text ?? "").Replace("\r\n", "\n").TrimEnd();
        if (string.IsNullOrWhiteSpace(line)) return;

        var now = DateTime.Now;
        var split = line.IndexOf('\n');
        var firstLine = split < 0 ? line : line[..split];
        var remainder = split < 0 ? "" : line[split..];
        var (level, project, normalizedFirst) = ParseHeader(firstLine);
        var normalizedLine = normalizedFirst + remainder;
        var entry = new LogEntry
        {
            Text = normalizedLine,
            Level = level,
            ProjectName = project,
            ProjectPath = !string.IsNullOrWhiteSpace(projectPath)
                ? NormalizeProjectPath(projectPath)
                : (!_scopeConfigured || accountId is null || string.Equals(accountId, _accountId, StringComparison.OrdinalIgnoreCase))
                    ? ResolveProjectPath(project)
                    : "",
            AccountId = accountId,
            CreatedAt = now,
        };
        _entries.Add(entry);
        var shouldRefreshRendered = PruneExpiredEntries(now);
        if (TrimOverflow())
            shouldRefreshRendered = true;

        if (shouldRefreshRendered)
            RefreshRendered();
        else if (EntryMatchesFilter(entry))
        {
            if (_selectedFailure is null)
                AppendRendered(entry);
            else
                RefreshRendered();
        }

        ScheduleChanged();
    }

    /// <summary>
    /// 开始新一轮执行前清除本轮项目的旧日志；准备阶段已经实时产生的日志可按时间保留。
    /// </summary>
    public int ClearProjectEntries(
        IEnumerable<QueueProjectItem> items,
        DateTime? preserveEntriesSince = null,
        string? accountId = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var projectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var path = NormalizeProjectPath(item.ProjectDir);
            if (!string.IsNullOrWhiteSpace(path))
                projectPaths.Add(path);

            AddProjectName(projectNames, item.Title);
            AddProjectName(projectNames, item.DisplayName);
            AddProjectName(projectNames, item.NewTitle);
            AddProjectName(projectNames, item.OriginalTitle);
        }

        if (projectPaths.Count == 0 && projectNames.Count == 0)
            return 0;

        var removed = _entries.RemoveAll(entry =>
        {
            if (accountId is not null && entry.AccountId is not null &&
                !string.Equals(entry.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
                return false;

            if (preserveEntriesSince.HasValue &&
                entry.CreatedAt >= preserveEntriesSince.Value)
            {
                return false;
            }

            var entryPath = NormalizeProjectPath(entry.ProjectPath);
            if (!string.IsNullOrWhiteSpace(entryPath))
                return projectPaths.Contains(entryPath);

            if (!string.IsNullOrWhiteSpace(entry.ProjectName) &&
                projectNames.Contains(entry.ProjectName.Trim()))
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(entry.ProjectName) &&
                   _nameIndex.TryGetValue(entry.ProjectName.Trim(), out var indexedPath) &&
                   projectPaths.Contains(NormalizeProjectPath(indexedPath));
        });

        if (removed > 0)
        {
            RefreshRendered();
            ScheduleChanged();
        }

        return removed;
    }

    /// <summary>开始“全部账号队列”新一轮执行前，清空日志面板，但保留每个项目最新的一条失败日志。</summary>
    public int ClearAllEntries()
    {
        if (_entries.Count == 0)
            return 0;

        var kept = new List<LogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = _entries.Count - 1; index >= 0; index--)
        {
            var identity = ProblemIdentity(_entries[index]);
            if (identity is null || !seen.Add(identity))
                continue;
            kept.Add(_entries[index]);
        }

        kept.Reverse();
        var removed = _entries.Count - kept.Count;
        _entries.Clear();
        _entries.AddRange(kept);
        RefreshRendered();
        ScheduleChanged();
        return removed;
    }

    public void UpdateSnapshot(IEnumerable<QueueProjectRowViewModel> rows, string? workspacePath, bool queueRunning)
    {
        IsRunning = queueRunning;
        WorkspaceLabel = _scopeConfigured && _accountId is null
            ? "全部 TikTok 账号的近期日志"
            : string.IsNullOrWhiteSpace(workspacePath)
            ? "TikTok队列工作目录：未选择"
            : $"TikTok队列工作目录：{workspacePath}";

        var list = rows.ToList();
        var running = list.Count(r => r.StatusText is QueueStepStatus.Running);
        var uploadDone = list.Count(r => r.UploadStatus == QueueStepStatus.Completed);
        var failed = list.Count(r => r.HasFailure);
        var completed = list.Count(r => r.StatusText == QueueStepStatus.Completed);
        var pending = list.Count(r => r.IsPendingUpload);
        SummaryText =
            $"项目数：{list.Count} | 运行中：{running} | 下载中：0 | 上传已完成：{uploadDone} | 待后续：{pending} | 失败：{failed} | 已完成：{completed}";

        var aliases = list.SelectMany(row =>
        {
            var path = NormalizeProjectPath(row.Item.ProjectDir);
            return new[] { row.Title, row.Item.DisplayName, row.Item.NewTitle, row.Item.OriginalTitle }
                .Where(name => !string.IsNullOrWhiteSpace(name) && path.Length > 0)
                .Select(name => (Name: name.Trim(), Path: path));
        });
        var nameIndex = aliases.GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => (Name: group.Key, Paths: group.Select(item => item.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray()))
            .Where(group => group.Paths.Length == 1)
            .ToDictionary(group => group.Name, group => group.Paths[0], StringComparer.OrdinalIgnoreCase);
        var aliasesChanged = nameIndex.Count != _nameIndex.Count || nameIndex.Any(pair =>
            !_nameIndex.TryGetValue(pair.Key, out var oldPath) ||
            !string.Equals(oldPath, pair.Value, StringComparison.OrdinalIgnoreCase));
        _nameIndex = nameIndex;

        var targetProjects = new List<LogProjectItem>
        {
            new() { Title = "全部项目", ProjectPath = "", StatusTone = "none" },
        };
        foreach (var row in list.Where(r => r.IsEnabled && !string.IsNullOrWhiteSpace(r.Title)))
        {
            targetProjects.Add(new LogProjectItem
            {
                Title = row.Title,
                ProjectPath = NormalizeProjectPath(row.Item.ProjectDir),
                AccountId = string.IsNullOrWhiteSpace(row.Item.AccountProfileId) ? _accountId : row.Item.AccountProfileId,
                StatusTone = ToneForRow(row),
                LastError = row.LastError,
            });
        }

        var projectsChanged = !ProjectListEquals(targetProjects);
        if (projectsChanged)
            Projects = targetProjects;
        if (_selectedProjectPath.Length > 0 && !Projects.Any(project => ProjectPathMatchesSelection(project.ProjectPath)))
            SelectedProjectPath = "";

        if (AutoFollowActiveProject && (!_scopeConfigured || _accountId is not null))
        {
            var active = list.FirstOrDefault(IsUploadRunning)
                         ?? list.FirstOrDefault(r => r.StatusText == QueueStepStatus.Running)
                         ?? list.FirstOrDefault(r => r.IsPendingUpload);
            if (active is not null)
                SelectedProjectPath = active.Item.ProjectDir;
        }

        if (_selectedProjectPath.Length > 0 && (projectsChanged || aliasesChanged))
        {
            UpdateSelectedFailure();
            RefreshRendered();
        }
        ScheduleChanged();
    }

    private bool ProjectListEquals(IReadOnlyList<LogProjectItem> target)
    {
        if (target.Count != Projects.Count)
            return false;

        for (var i = 0; i < target.Count; i++)
        {
            var a = target[i];
            var b = Projects[i];
            if (!string.Equals(a.Title, b.Title, StringComparison.Ordinal) ||
                !string.Equals(a.ProjectPath, b.ProjectPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(a.AccountId, b.AccountId, StringComparison.Ordinal) ||
                !string.Equals(a.StatusTone, b.StatusTone, StringComparison.Ordinal) ||
                !string.Equals(a.LastError, b.LastError, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    public string BuildCopyText() =>
        string.Join(Environment.NewLine, RenderedEntries.Select(entry => entry.Text));

    internal async Task RestoreProjectHistoryAsync(LogProjectItem project, string? databasePath = null)
    {
        var projectPath = project.ProjectPath;
        if (string.IsNullOrWhiteSpace(projectPath))
            return;

        var scope = _accountId;
        var accountId = project.AccountId ?? scope;
        var history = await Task.Run(() => TikTokExecutionHistoryService.LoadRecentProjectEvents(
            projectPath, databasePath: databasePath, accountProfileId: accountId));
        if (!ProjectPathMatchesSelection(projectPath) ||
            !string.Equals(_accountId, scope, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var added = false;
        foreach (var entry in history)
        {
            if (_entries.Any(live => string.Equals(live.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                    MatchesProject(live, projectPath) &&
                    Math.Abs((live.CreatedAt - entry.CreatedAt).TotalSeconds) < 2 &&
                    live.Text.EndsWith(entry.Message, StringComparison.Ordinal)))
            {
                continue;
            }

            var level = entry.Failed ? "error" : "warn";
            _entries.Add(new LogEntry
            {
                Text = BuildHeaderLine(entry.CreatedAt.ToString("HH:mm:ss"), level, project.Title, entry.Message),
                Level = level,
                AccountId = accountId,
                ProjectName = project.Title,
                ProjectPath = projectPath,
                CreatedAt = entry.CreatedAt,
            });
            added = true;
        }

        if (!added)
            return;

        var ordered = _entries.OrderBy(entry => entry.CreatedAt).ToArray();
        _entries.Clear();
        _entries.AddRange(ordered);
        TrimOverflow();
        RefreshRendered();
        ScheduleChanged();
    }

    private bool PruneExpiredEntries(DateTime now)
    {
        var cutoff = now - Retention;
        var failureCutoff = now.AddDays(-TikTokExecutionHistoryService.FailureRetentionDays);
        return _entries.RemoveAll(entry =>
            entry.CreatedAt < (IsProblemEntry(entry) ? failureCutoff : cutoff)) > 0;
    }

    private void AppendRendered(LogEntry entry)
    {
        while (RenderedEntries.Count >= MaxRendered)
            RenderedEntries.RemoveAt(0);
        RenderedEntries.Add(entry);
    }

    private bool TrimOverflow()
    {
        if (_entries.Count <= MaxEntries)
            return false;

        var problems = _entries.Where(IsProblemEntry).ToList();
        var problemsToKeep = problems.Count > MaxEntries
            ? problems.TakeLast(MaxEntries).ToList()
            : problems;
        var progressRoom = Math.Max(0, MaxEntries - problemsToKeep.Count);
        var progressToKeep = _entries.Where(entry => !IsProblemEntry(entry)).TakeLast(progressRoom);
        var keep = new HashSet<LogEntry>(problemsToKeep);
        foreach (var entry in progressToKeep)
            keep.Add(entry);
        return _entries.RemoveAll(entry => !keep.Contains(entry)) > 0;
    }

    private void UpdateSelectedFailure()
    {
        var project = Projects.FirstOrDefault(item => ProjectPathMatchesSelection(item.ProjectPath));
        var reason = project?.LastError.Replace("\r\n", "\n").Trim() ?? "";
        if (project is not { StatusTone: "failed" } || reason.Length == 0)
        {
            _selectedFailure = null;
            return;
        }

        var summary = $"[{project.Title}] 队列保存的失败原因：{reason}";
        if (_selectedFailure is not { } previous || previous.Entry.Text != summary ||
            !string.Equals(previous.Entry.ProjectPath, project.ProjectPath, StringComparison.OrdinalIgnoreCase))
        {
            _selectedFailure = (new LogEntry
            {
                Text = summary,
                Level = "error",
                ProjectName = project.Title,
                ProjectPath = project.ProjectPath,
                AccountId = project.AccountId,
            }, reason);
        }
    }

    private IReadOnlyList<LogEntry> VisibleEntries()
    {
        var visible = FilterEntries().TakeLast(MaxRendered).ToList();
        if (_selectedFailure is { } fallback)
        {
            if (!visible.Any(entry => IsProblemEntry(entry) && entry.Text.Contains(fallback.Reason, StringComparison.Ordinal)))
            {
                if (visible.Count == MaxRendered) visible.RemoveAt(0);
                visible.Add(fallback.Entry);
            }
        }
        return visible;
    }

    private void RefreshRendered()
    {
        RenderedEntries.Clear();
        foreach (var entry in VisibleEntries())
            RenderedEntries.Add(entry);
    }

    private static bool IsProblemEntry(LogEntry entry) =>
        IsProblemLevel(entry.Level);

    private static string? ProblemIdentity(LogEntry entry)
    {
        if (!IsProblemEntry(entry))
            return null;
        if (!string.IsNullOrWhiteSpace(entry.ProjectPath))
            return "path:" + NormalizeProjectPath(entry.ProjectPath);
        if (!string.IsNullOrWhiteSpace(entry.ProjectName))
            return "name:" + entry.AccountId + ":" + entry.ProjectName.Trim();
        return null;
    }

    private bool EntryMatchesFilter(LogEntry entry)
    {
        if (_accountId is not null && !string.Equals(entry.AccountId, _accountId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (ProblemsOnly)
        {
            if (!IsProblemLevel(entry.Level)
                && !ContainsProblemKeyword(entry.Text))
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(SelectedProjectPath))
            return true;

        return MatchesProject(entry, SelectedProjectPath);
    }

    private bool ProjectPathMatchesSelection(string projectPath) =>
        _selectedProjectPath.Length > 0 &&
        string.Equals(_selectedProjectPath, projectPath, StringComparison.OrdinalIgnoreCase);

    private bool MatchesProject(LogEntry entry, string projectPath)
    {
        var entryPath = entry.ProjectPath.Length > 0 ? entry.ProjectPath : ResolveProjectPath(entry.ProjectName);
        return string.Equals(entryPath, projectPath, StringComparison.OrdinalIgnoreCase);
    }

    private IEnumerable<LogEntry> FilterEntries() => _entries.Where(EntryMatchesFilter);

    private void ScheduleChanged()
    {
        if (_changedScheduled) return;
        _changedScheduled = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _changedScheduled = false;
            Changed?.Invoke();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private string ResolveProjectPath(string projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName)) return "";
        return _nameIndex.TryGetValue(projectName.Trim(), out var path) ? path : "";
    }

    private static void AddProjectName(ISet<string> names, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            names.Add(value.Trim());
    }

    private static string NormalizeProjectPath(string? path)
    {
        var value = (path ?? "").Trim();
        if (string.IsNullOrWhiteSpace(value))
            return "";

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch
        {
            return value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public static string InferLevel(string text)
        => LogMessageLevelClassifier.InferLevel(text);

    public static string NormalizeLevel(string level)
    {
        var normalized = (level ?? "").Trim().ToLowerInvariant();
        return normalized switch
        {
            "e" or "err" or "error" or "fail" or "failed" or "failure" => "error",
            "w" or "warn" or "warning" => "warn",
            "ok" or "success" or "succeeded" or "done" => "success",
            _ => "info",
        };
    }

    public static IBrush BrushForLevel(string level) => NormalizeLevel(level) switch
    {
        "error" => Brushes.Firebrick,
        "warn" => Brushes.DarkOrange,
        "success" => Brushes.SeaGreen,
        _ => Brushes.Black,
    };

    public static IBrush AccentBrushForLevel(string level) => BrushForLevel(level);

    public static IBrush TimestampForeground => Brushes.Gray;

    public static string FormatLevel(string level) => NormalizeLevel(level) switch
    {
        "error" => "ERROR",
        "warn" => "WARN",
        "success" => "SUCCESS",
        _ => "INFO",
    };

    private static (string Level, string Project, string Line) ParseHeader(string line)
    {
        var match = HeaderRegex.Match(line);
        if (!match.Success)
        {
            var inferred = InferLevel(line);
            return (inferred, "", line);
        }

        var declaredLevel = NormalizeLevel(match.Groups["level"].Value);
        var project = match.Groups["project"].Value.Trim();
        var rest = match.Groups["rest"].Value.TrimStart();
        var inferredLevel = InferLevel(rest);
        var level = declaredLevel == "info" && inferredLevel != "info"
            ? inferredLevel
            : declaredLevel;
        var normalizedLine = BuildHeaderLine(
            match.Groups["time"].Value.Trim(),
            level,
            project,
            rest);
        return (level, project, normalizedLine);
    }

    private static bool IsProblemLevel(string level) =>
        NormalizeLevel(level) is "error" or "warn";

    private static bool ContainsProblemKeyword(string text)
    {
        if (text.Contains("接口上传：表单「", StringComparison.Ordinal))
            return false;
        return ContainsAny(text, "失败", "错误", "异常", "无法", "终止", "超时", "重试", "兜底", "警告",
            "failed", "failure", "error", "exception", "retry", "timeout", "warn", "warning");
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static string BuildHeaderLine(string time, string level, string project, string rest)
    {
        var projectPart = string.IsNullOrWhiteSpace(project) ? "" : $" [{project}]";
        return $"[{time}] {FormatLevel(level)}{projectPart} {rest}".TrimEnd();
    }

    private static string ToneForRow(QueueProjectRowViewModel row)
    {
        if (row.HasFailure)
            return "failed";
        if (IsUploadRunning(row))
            return "running";
        if (row.StatusText == QueueStepStatus.Running)
            return "running";
        if (row.IsUploadCompleted)
            return "ok";
        if (row.StatusText == QueueStepStatus.WaitingUploadSlot || row.IsPendingUpload)
            return "waiting";
        return "none";
    }

    private static bool IsUploadRunning(QueueProjectRowViewModel row) =>
        string.Equals(row.Item.CurrentStep, QueueStepRegistry.UploadSeries, StringComparison.Ordinal)
        || string.Equals(row.UploadStatus, QueueStepStatus.Running, StringComparison.Ordinal);
}
