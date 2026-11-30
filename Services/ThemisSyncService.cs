using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ThemisOJ.Models;

namespace ThemisOJ.Services;

public sealed partial class ThemisSyncService : BackgroundService
{
    private readonly DataStore _store;
    private readonly RealtimeEventBus _events;
    private readonly ILogger<ThemisSyncService> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _processedLogTimestamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounceTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = [];
    private List<string> _watchedDirs = [];
    private readonly object _watcherLock = new();

    public DateTime? LastSyncAt { get; private set; }
    public int LastSyncedCount { get; private set; }
    public string LastSyncMessage { get; private set; } = "Chưa đồng bộ";

    private static readonly Dictionary<string, string> LanguageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cpp"] = ".cpp",
        ["c"] = ".c",
        ["py"] = ".py",
        ["pas"] = ".pas",
        ["java"] = ".java"
    };

    [GeneratedRegex(@"\[([^\[\]]+)\]\[([^\[\]]+)\]", RegexOptions.Compiled)]
    private static partial Regex BracketNameRegex();

    [GeneratedRegex(@"^([^\s‣:>\-\|]+)\s*(?:‣|->|:|>|\|)\s*([^\s:]+)\s*:\s*(.+)$", RegexOptions.Compiled)]
    private static partial Regex LogHeaderRegex();

    [GeneratedRegex(@"[-+]?\d+(?:[.,]\d+)?", RegexOptions.Compiled)]
    private static partial Regex NumberRegex();

    public ThemisSyncService(DataStore store, RealtimeEventBus events, ILogger<ThemisSyncService> logger)
    {
        _store = store;
        _events = events;
        _logger = logger;
    }

    public (bool Ok, string Error, string FileName) WriteSubmissionToThemis(
        string username,
        string problemCode,
        string language,
        string code)
    {
        if (!LanguageExtensions.TryGetValue(language, out var ext))
        {
            return (false, $"Ngôn ngữ '{language}' không được hỗ trợ.", string.Empty);
        }

        var settings = _store.GetSettings();
        if (string.IsNullOrWhiteSpace(settings.SubmissionsDir))
        {
            return (false, "Chưa cấu hình thư mục nhận bài của Themis (SubmissionsDir).", string.Empty);
        }

        try
        {
            Directory.CreateDirectory(settings.SubmissionsDir);

            string targetPath;
            string relativeName;

            if (settings.NamingMode == "UserSubfolder")
            {
                var userDir = Path.Combine(settings.SubmissionsDir, username);
                Directory.CreateDirectory(userDir);

                // Remove older extensions for the same problem in user folder
                foreach (var oldExt in LanguageExtensions.Values)
                {
                    var oldFile = Path.Combine(userDir, $"{problemCode}{oldExt}");
                    if (File.Exists(oldFile) && !oldExt.Equals(ext, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(oldFile); } catch { }
                    }
                }

                relativeName = Path.Combine(username, $"{problemCode}{ext}");
                targetPath = Path.Combine(settings.SubmissionsDir, relativeName);
            }
            else
            {
                // Standard Themis online format: [username][problem].ext
                relativeName = $"[{username}][{problemCode}]{ext}";
                targetPath = Path.Combine(settings.SubmissionsDir, relativeName);
            }

            File.WriteAllText(targetPath, code, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return (true, string.Empty, relativeName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write submission for {User} / {Problem}", username, problemCode);
            return (false, $"Không thể ghi file bài nộp vào thư mục Themis: {ex.Message}", string.Empty);
        }
    }

    private static List<string> GetLogSearchRoots(ThemisSettings settings)
    {
        var roots = new List<string>();
        void AddIfValid(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!roots.Any(r => r.Equals(full, StringComparison.OrdinalIgnoreCase)))
                roots.Add(full);
        }

        // Prefer parent Contestants folder when LogsDir is "<Contestants>\Logs" so both Logs\ and <user>\*.log are scanned
        if (!string.IsNullOrWhiteSpace(settings.LogsDir))
        {
            var logName = Path.GetFileName(settings.LogsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (logName.Equals("Logs", StringComparison.OrdinalIgnoreCase))
            {
                AddIfValid(Path.GetDirectoryName(settings.LogsDir));
            }
            AddIfValid(settings.LogsDir);
        }
        if (!string.IsNullOrWhiteSpace(settings.SubmissionsDir))
        {
            AddIfValid(Path.Combine(settings.SubmissionsDir, "Logs"));
            AddIfValid(settings.SubmissionsDir);
        }
        return roots;
    }

    private static IEnumerable<string> EnumerateLogCandidates(string root)
    {
        foreach (var pattern in new[] { "*.log", "*.txt" })
        {
            foreach (var file in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
            {
                if (file.Contains("$History", StringComparison.OrdinalIgnoreCase)) continue;
                yield return file;
            }
        }
    }

    public (int UpdatedCount, string Message) SyncLogsNow(bool forceRescan = false)
    {
        var settings = _store.GetSettings();
        var roots = GetLogSearchRoots(settings);
        if (roots.Count == 0)
        {
            LastSyncAt = DateTime.UtcNow;
            LastSyncedCount = 0;
            LastSyncMessage = $"Thư mục Logs không tồn tại: {settings.LogsDir}";
            return (0, LastSyncMessage);
        }

        if (forceRescan)
        {
            _processedLogTimestamps.Clear();
        }

        int updated = 0;
        int totalFiles = 0;
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var problems = _store.GetAllProblems().ToDictionary(p => p.Code, StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var root in roots)
            {
                foreach (var logPath in EnumerateLogCandidates(root))
                {
                    if (!seenFiles.Add(logPath)) continue;
                    totalFiles++;

                    var lastWrite = File.GetLastWriteTimeUtc(logPath);
                    if (!forceRescan &&
                        _processedLogTimestamps.TryGetValue(logPath, out var seenWrite) &&
                        seenWrite >= lastWrite)
                    {
                        continue;
                    }

                    if (TryParseThemisLog(logPath, root, problems, out var parsed))
                    {
                        _processedLogTimestamps[logPath] = lastWrite;
                        if (_store.UpdateJudgeResult(
                                parsed.Username,
                                parsed.ProblemCode,
                                parsed.Score,
                                parsed.Status,
                                parsed.LogContent,
                                lastWrite))
                        {
                            updated++;
                        }
                    }
                }
            }

            LastSyncAt = DateTime.UtcNow;
            LastSyncedCount = updated;
            LastSyncMessage = $"Đã đồng bộ ({updated} bài cập nhật / {totalFiles} file log lúc {DateTime.Now:HH:mm:ss})";
            if (updated > 0)
            {
                _events.Publish("judge-updated", "{\"bulk\":true}");
            }
            return (updated, LastSyncMessage);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error syncing Themis logs from {Dir}", settings.LogsDir);
            LastSyncAt = DateTime.UtcNow;
            LastSyncMessage = $"Lỗi đọc thư mục Logs: {ex.Message}";
            return (updated, LastSyncMessage);
        }
    }

    public int CleanThemisSubmissionFiles()
    {
        var settings = _store.GetSettings();
        var tasksFull = string.IsNullOrWhiteSpace(settings.TasksDir)
            ? string.Empty
            : Path.GetFullPath(settings.TasksDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        bool IsInsideTasksDir(string path)
        {
            if (string.IsNullOrEmpty(tasksFull)) return false;
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full.Equals(tasksFull, StringComparison.OrdinalIgnoreCase) ||
                   full.StartsWith(tasksFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        int deleted = 0;

        void CleanFilesOnly(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || IsInsideTasksDir(dir)) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(file); deleted++; } catch { }
                }
            }
            catch { }
        }

        CleanFilesOnly(settings.SubmissionsDir);
        CleanFilesOnly(settings.LogsDir);

        // Also clean sibling Contestants folder (e.g. C:\HeThongChamBai\Contestants\<user>\...)
        var contestantsCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settings.SubmissionsDir))
        {
            var subParent = Path.GetDirectoryName(settings.SubmissionsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrWhiteSpace(subParent))
                contestantsCandidates.Add(Path.Combine(subParent, "Contestants"));
        }
        if (!string.IsNullOrWhiteSpace(settings.LogsDir))
        {
            var logTrimmed = settings.LogsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var logParent = Path.GetDirectoryName(logTrimmed);
            if (!string.IsNullOrWhiteSpace(logParent) &&
                Path.GetFileName(logParent).Equals("Contestants", StringComparison.OrdinalIgnoreCase))
            {
                contestantsCandidates.Add(logParent);
            }
        }

        foreach (var cDir in contestantsCandidates)
        {
            if (!Directory.Exists(cDir) || IsInsideTasksDir(cDir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(cDir, "*", SearchOption.TopDirectoryOnly))
                {
                    try { File.Delete(file); deleted++; } catch { }
                }
                foreach (var sub in Directory.EnumerateDirectories(cDir))
                {
                    if (Path.GetFileName(sub).Equals("Logs", StringComparison.OrdinalIgnoreCase))
                    {
                        CleanFilesOnly(sub);
                    }
                    else
                    {
                        try
                        {
                            deleted += Directory.EnumerateFiles(sub, "*", SearchOption.AllDirectories).Count();
                            Directory.Delete(sub, recursive: true);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        _processedLogTimestamps.Clear();
        LastSyncMessage = $"Đã dọn sạch {deleted} file rác lúc {DateTime.Now:HH:mm:ss}";
        return deleted;
    }

    public (int AddedCount, List<string> DiscoveredCodes) ScanProblemsFromTasksDir()
    {
        var settings = _store.GetSettings();
        var discovered = new List<string>();
        int added = 0;

        if (string.IsNullOrWhiteSpace(settings.TasksDir) || !Directory.Exists(settings.TasksDir))
        {
            return (0, discovered);
        }

        foreach (var dir in Directory.EnumerateDirectories(settings.TasksDir))
        {
            var code = Path.GetFileName(dir).Trim().ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(code)) continue;
            discovered.Add(code);

            if (_store.GetProblem(code) is null)
            {
                // Check if there's a statement txt/md file inside the task folder
                var statement = $"Bài tập {code} (được quét từ thư mục Tasks của Themis).";
                var txtCandidate = Directory.EnumerateFiles(dir, "*.txt", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (txtCandidate is not null)
                {
                    try
                    {
                        var content = File.ReadAllText(txtCandidate);
                        if (!string.IsNullOrWhiteSpace(content) && content.Length < 20_000)
                        {
                            statement = content;
                        }
                    }
                    catch { }
                }

                var res = _store.UpsertProblem(new ProblemInfo
                {
                    Code = code,
                    Title = code,
                    Statement = statement,
                    MaxScore = 10.0,
                    TimeLimitSec = 1.0,
                    MemoryLimitMb = 256
                });
                if (res.Ok) added++;
            }
        }

        return (added, discovered);
    }

    public string? FindStatementFile(string problemCode)
    {
        var tasksDir = _store.GetSettings().TasksDir;
        if (string.IsNullOrWhiteSpace(tasksDir) || !Directory.Exists(tasksDir))
            return null;

        string[] exts = [".pdf", ".txt", ".md", ".docx"];
        var taskSubdir = Path.Combine(tasksDir, problemCode);
        if (Directory.Exists(taskSubdir))
        {
            foreach (var ext in exts)
            {
                var match = Directory.EnumerateFiles(taskSubdir, "*" + ext, SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (match is not null) return match;
            }
        }

        foreach (var ext in exts)
        {
            var direct = Path.Combine(tasksDir, problemCode + ext);
            if (File.Exists(direct)) return direct;
        }

        return null;
    }

    public int GetTestCount(string problemCode)
    {
        var tasksDir = _store.GetSettings().TasksDir;
        if (string.IsNullOrWhiteSpace(tasksDir)) return 0;
        var taskSubdir = Path.Combine(tasksDir, problemCode);
        if (!Directory.Exists(taskSubdir)) return 0;
        try
        {
            return Directory.EnumerateDirectories(taskSubdir).Count();
        }
        catch
        {
            return 0;
        }
    }

    public void RestartWatcher()
    {
        lock (_watcherLock)
        {
            foreach (var w in _watchers) w.Dispose();
            _watchers.Clear();
            _watchedDirs.Clear();
            EnsureWatcherLocked();
        }
    }

    private void EnsureWatcherLocked()
    {
        var settings = _store.GetSettings();
        var roots = GetLogSearchRoots(settings);
        if (roots.Count == 0) return;

        if (_watchers.Count > 0 && _watchedDirs.SequenceEqual(roots, StringComparer.OrdinalIgnoreCase))
            return;

        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        _watchedDirs = roots;

        foreach (var dir in roots)
        {
            foreach (var filter in new[] { "*.log", "*.txt" })
            {
                var watcher = new FileSystemWatcher(dir, filter)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                watcher.Created += OnLogFileEvent;
                watcher.Changed += OnLogFileEvent;
                watcher.Renamed += OnLogFileEvent;
                _watchers.Add(watcher);
            }
        }
    }

    private void OnLogFileEvent(object sender, FileSystemEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.FullPath)) return;
        if (e.FullPath.Contains("$History", StringComparison.OrdinalIgnoreCase)) return;

        // Debounce 150ms per file so Themis finishes flushing the log before we read it
        var cts = new CancellationTokenSource();
        if (_debounceTokens.TryGetValue(e.FullPath, out var prev))
        {
            prev.Cancel();
            prev.Dispose();
        }
        _debounceTokens[e.FullPath] = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token);
                if (!ProcessSingleLogFile(e.FullPath))
                {
                    // Retry if Themis is still writing/locking the log file
                    await Task.Delay(800, cts.Token);
                    if (!ProcessSingleLogFile(e.FullPath))
                    {
                        await Task.Delay(1500, cts.Token);
                        ProcessSingleLogFile(e.FullPath);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Watcher failed processing {File}", e.FullPath);
            }
        });
    }

    private bool ProcessSingleLogFile(string logPath)
    {
        if (!File.Exists(logPath)) return false;
        var settings = _store.GetSettings();
        var lastWrite = File.GetLastWriteTimeUtc(logPath);
        if (_processedLogTimestamps.TryGetValue(logPath, out var seen) && seen >= lastWrite)
            return true;

        var problems = _store.GetAllProblems().ToDictionary(p => p.Code, StringComparer.OrdinalIgnoreCase);
        var scanRoot = GetLogSearchRoots(settings).FirstOrDefault() ?? settings.LogsDir;
        if (!TryParseThemisLog(logPath, scanRoot, problems, out var parsed))
            return false;

        _processedLogTimestamps[logPath] = lastWrite;
        if (_store.UpdateJudgeResult(parsed.Username, parsed.ProblemCode, parsed.Score, parsed.Status, parsed.LogContent, lastWrite))
        {
            LastSyncAt = DateTime.UtcNow;
            LastSyncedCount = 1;
            LastSyncMessage = $"Cập nhật tức thời: {parsed.Username} - {parsed.ProblemCode} ({DateTime.Now:HH:mm:ss})";
            _events.Publish("judge-updated", System.Text.Json.JsonSerializer.Serialize(new
            {
                username = parsed.Username,
                problemCode = parsed.ProblemCode,
                score = parsed.Score,
                status = parsed.Status
            }));
        }
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial scan once at startup
        try
        {
            SyncLogsNow(forceRescan: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Initial Themis sync failed");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            lock (_watcherLock)
            {
                EnsureWatcherLocked();
            }

            var interval = Math.Clamp(_store.GetSettings().SyncIntervalSeconds, 5, 300);
            await Task.Delay(TimeSpan.FromSeconds(interval), stoppingToken);

            // Light fallback sweep only if watcher is not active (e.g., LogsDir didn't exist yet)
            if (_watchers.Count == 0)
            {
                try
                {
                    SyncLogsNow(forceRescan: false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fallback Themis sync failed");
                }
            }
        }
    }

    private static bool TryParseThemisLog(
        string logPath,
        string logsRootDir,
        Dictionary<string, ProblemInfo> problems,
        out (string Username, string ProblemCode, double Score, string Status, string LogContent) result)
    {
        result = default;
        string content;
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            content = reader.ReadToEnd();
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(content)) return false;

        var lines = content.Split(["\r\n", "\n"], StringSplitOptions.None);
        var firstLine = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? string.Empty;

        string username = string.Empty;
        string problemCode = string.Empty;
        string rawResultPart = string.Empty;

        // 1. Try parsing header line: "nguyenvana‣SUM: 10.00"
        var headerMatch = LogHeaderRegex().Match(firstLine);
        if (headerMatch.Success)
        {
            username = headerMatch.Groups[1].Value.Trim();
            problemCode = headerMatch.Groups[2].Value.Trim().ToUpperInvariant();
            rawResultPart = headerMatch.Groups[3].Value.Trim();
        }

        // 2. Fallback/override from filename: "[nguyenvana][SUM].cpp.log"
        var fileName = Path.GetFileName(logPath);
        var bracketMatch = BracketNameRegex().Match(fileName);
        if (bracketMatch.Success)
        {
            if (string.IsNullOrEmpty(username)) username = bracketMatch.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(problemCode)) problemCode = bracketMatch.Groups[2].Value.Trim().ToUpperInvariant();
        }
        else
        {
            // 3. Fallback from subfolder: "Logs\nguyenvana\SUM.cpp.log" or "Contestants\nguyenvana\SUM.cpp.log"
            var rel = Path.GetRelativePath(logsRootDir, logPath);
            var parts = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                if (string.IsNullOrEmpty(username))
                {
                    var folderUser = parts.Take(parts.Length - 1)
                        .FirstOrDefault(p => p != ".." && p != "." && !p.Equals("Logs", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(folderUser)) username = folderUser.Trim();
                }
                if (string.IsNullOrEmpty(problemCode))
                {
                    var probName = parts[^1];
                    // Strip .log and source extension
                    if (probName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                        probName = probName[..^4];
                    probName = Path.GetFileNameWithoutExtension(probName);
                    problemCode = probName.Trim().ToUpperInvariant();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(problemCode))
            return false;

        // Determine score and status
        double score = 0.0;
        string status = "Judged";

        var resultText = string.IsNullOrEmpty(rawResultPart) ? firstLine : rawResultPart;
        if (resultText.Contains("Dịch lỗi", StringComparison.OrdinalIgnoreCase) ||
            resultText.Contains("Compile", StringComparison.OrdinalIgnoreCase))
        {
            score = 0.0;
            status = "CE";
        }
        else
        {
            var numMatch = NumberRegex().Match(resultText);
            if (numMatch.Success)
            {
                var normalized = numMatch.Value.Replace(',', '.');
                if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedScore))
                {
                    score = parsedScore;
                }
            }

            double maxScore = problems.TryGetValue(problemCode, out var prob) ? prob.MaxScore : 10.0;
            if (score >= maxScore - 1e-6 && maxScore > 0)
            {
                status = "AC";
            }
            else if (score > 0)
            {
                status = "Partial";
            }
            else if (content.Contains("Chạy quá thời gian", StringComparison.OrdinalIgnoreCase) ||
                     content.Contains("Time limit", StringComparison.OrdinalIgnoreCase))
            {
                status = "TLE";
            }
            else if (content.Contains("Lỗi thực thi", StringComparison.OrdinalIgnoreCase) ||
                     content.Contains("Runtime", StringComparison.OrdinalIgnoreCase))
            {
                status = "RTE";
            }
            else
            {
                status = "WA";
            }
        }

        result = (username, problemCode, Math.Round(score, 2), status, content);
        return true;
    }
}
