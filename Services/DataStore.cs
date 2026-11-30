using System.Security.Cryptography;
using System.Text.Json;
using ThemisOJ.Models;

namespace ThemisOJ.Services;

public sealed class DataStore
{
    private readonly string _dataDir;
    private readonly string _usersFile;
    private readonly string _problemsFile;
    private readonly string _submissionsFile;
    private readonly string _settingsFile;
    private readonly object _lock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private List<UserAccount> _users = [];
    private List<ProblemInfo> _problems = [];
    // Key: "{username.ToLowerInvariant()}::{problemCode.ToLowerInvariant()}"
    private Dictionary<string, LatestSubmission> _latestSubmissions = new(StringComparer.OrdinalIgnoreCase);
    private ThemisSettings _settings = new();
    private readonly List<AccessLogEntry> _recentAccessLogs = [];
    private long _dataVersion = 1;

    public long DataVersion => Interlocked.Read(ref _dataVersion);

    public DataStore(IWebHostEnvironment env, IConfiguration configuration)
    {
        _dataDir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(_dataDir);

        _usersFile = Path.Combine(_dataDir, "users.json");
        _problemsFile = Path.Combine(_dataDir, "problems.json");
        _submissionsFile = Path.Combine(_dataDir, "submissions.json");
        _settingsFile = Path.Combine(_dataDir, "settings.json");

        LoadAll(configuration);
    }

    private void LoadAll(IConfiguration configuration)
    {
        lock (_lock)
        {
            _users = ReadJson<List<UserAccount>>(_usersFile) ?? [];
            _problems = ReadJson<List<ProblemInfo>>(_problemsFile) ?? [];
            var subList = ReadJson<List<LatestSubmission>>(_submissionsFile) ?? [];
            _latestSubmissions = new Dictionary<string, LatestSubmission>(StringComparer.OrdinalIgnoreCase);
            foreach (var sub in subList)
            {
                _latestSubmissions[MakeKey(sub.Username, sub.ProblemCode)] = sub;
            }

            var savedSettings = ReadJson<ThemisSettings>(_settingsFile);
            if (savedSettings is not null)
            {
                _settings = savedSettings;
            }
            else
            {
                var sec = configuration.GetSection("Themis");
                _settings = new ThemisSettings
                {
                    SubmissionsDir = sec["SubmissionsDir"] ?? @"C:\Themis\Submissions",
                    LogsDir = sec["LogsDir"] ?? @"C:\Themis\Logs",
                    TasksDir = sec["TasksDir"] ?? @"C:\Themis\Tasks",
                    NamingMode = sec["NamingMode"] ?? "BracketPrefix",
                    SyncIntervalSeconds = sec.GetValue("SyncIntervalSeconds", 2)
                };
                SaveSettingsLocked();
            }

            // Seed default admin account if no users exist
            if (_users.Count == 0)
            {
                _users.Add(new UserAccount
                {
                    Username = "admin",
                    FullName = "Quản trị viên (Admin)",
                    PasswordHash = HashPassword("admin123"),
                    Role = "Admin",
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                });
                SaveUsersLocked();
            }

            // Seed sample problem if empty
            if (_problems.Count == 0)
            {
                _problems.Add(new ProblemInfo
                {
                    Code = "SUM",
                    Title = "Tổng hai số (Bài mẫu)",
                    Statement = "Cho hai số nguyên a và b. Tính tổng a + b.\n\nDữ liệu vào: Gồm một dòng chứa hai số nguyên a, b (|a|, |b| <= 10^9).\nKết quả: In ra một số nguyên duy nhất là a + b.",
                    MaxScore = 10.0,
                    TimeLimitSec = 1.0,
                    MemoryLimitMb = 256,
                    Order = 1
                });
                SaveProblemsLocked();
            }
        }
    }

    private static string MakeKey(string username, string problemCode) =>
        $"{username.Trim().ToLowerInvariant()}::{problemCode.Trim().ToLowerInvariant()}";

    // --- Users ---
    public List<UserAccount> GetAllUsers()
    {
        lock (_lock)
        {
            return _users.Select(CloneUser).ToList();
        }
    }

    public UserAccount? GetUserByUsername(string username)
    {
        lock (_lock)
        {
            var u = _users.FirstOrDefault(x => x.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase));
            return u is null ? null : CloneUser(u);
        }
    }

    public UserAccount? ValidateLogin(string username, string password)
    {
        lock (_lock)
        {
            var u = _users.FirstOrDefault(x => x.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase));
            if (u is null || !u.IsActive) return null;
            if (!VerifyPassword(password, u.PasswordHash)) return null;
            u.LastLoginAt = DateTime.UtcNow;
            SaveUsersLocked();
            return CloneUser(u);
        }
    }

    public (bool Ok, string Error, UserAccount? User) CreateUser(string username, string fullName, string password, string role)
    {
        username = username.Trim();
        if (string.IsNullOrWhiteSpace(username) || username.Length < 2)
            return (false, "Tên đăng nhập phải có ít nhất 2 ký tự.", null);
        if (username.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.'))
            return (false, "Tên đăng nhập chỉ được chứa chữ, số, dấu gạch dưới (_), gạch ngang (-) hoặc dấu chấm (.).", null);
        if (string.IsNullOrEmpty(password) || password.Length < 3)
            return (false, "Mật khẩu phải có ít nhất 3 ký tự.", null);

        lock (_lock)
        {
            if (_users.Any(x => x.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))
                return (false, $"Tài khoản '{username}' đã tồn tại.", null);

            var user = new UserAccount
            {
                Username = username,
                FullName = string.IsNullOrWhiteSpace(fullName) ? username : fullName.Trim(),
                PasswordHash = HashPassword(password),
                Role = role == "Admin" ? "Admin" : "Contestant",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            };
            _users.Add(user);
            SaveUsersLocked();
            return (true, string.Empty, CloneUser(user));
        }
    }

    public (bool Ok, string Error) UpdateUser(string id, string? fullName, string? role, bool? isActive, string? newPassword)
    {
        lock (_lock)
        {
            var user = _users.FirstOrDefault(x => x.Id == id);
            if (user is null) return (false, "Không tìm thấy tài khoản.");

            if (fullName is not null) user.FullName = fullName.Trim();
            if (role is not null && (role == "Admin" || role == "Contestant"))
            {
                // Prevent locking out the last admin
                if (user.Role == "Admin" && role != "Admin" && _users.Count(x => x.Role == "Admin" && x.IsActive) <= 1)
                    return (false, "Không thể hạ quyền Admin cuối cùng.");
                user.Role = role;
            }
            if (isActive.HasValue)
            {
                if (user.Role == "Admin" && !isActive.Value && _users.Count(x => x.Role == "Admin" && x.IsActive) <= 1)
                    return (false, "Không thể khóa Admin cuối cùng.");
                user.IsActive = isActive.Value;
            }
            if (!string.IsNullOrEmpty(newPassword))
            {
                if (newPassword.Length < 3) return (false, "Mật khẩu mới phải có ít nhất 3 ký tự.");
                user.PasswordHash = HashPassword(newPassword);
            }

            SaveUsersLocked();
            return (true, string.Empty);
        }
    }

    public (bool Ok, string Error) ChangeOwnPassword(string username, string currentPassword, string newPassword)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 3)
            return (false, "Mật khẩu mới phải có ít nhất 3 ký tự.");

        lock (_lock)
        {
            var user = _users.FirstOrDefault(x => x.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            if (user is null) return (false, "Không tìm thấy tài khoản.");
            if (!VerifyPassword(currentPassword, user.PasswordHash))
                return (false, "Mật khẩu hiện tại không đúng.");

            user.PasswordHash = HashPassword(newPassword);
            SaveUsersLocked();
            return (true, string.Empty);
        }
    }

    public (bool Ok, string Error) DeleteUser(string id, string currentAdminUsername)
    {
        lock (_lock)
        {
            var user = _users.FirstOrDefault(x => x.Id == id);
            if (user is null) return (false, "Không tìm thấy tài khoản.");
            if (user.Username.Equals(currentAdminUsername, StringComparison.OrdinalIgnoreCase))
                return (false, "Không thể tự xóa tài khoản đang đăng nhập.");
            if (user.Role == "Admin" && _users.Count(x => x.Role == "Admin") <= 1)
                return (false, "Không thể xóa Admin cuối cùng.");

            _users.Remove(user);
            SaveUsersLocked();
            return (true, string.Empty);
        }
    }

    // --- Problems ---
    public List<ProblemInfo> GetAllProblems()
    {
        lock (_lock)
        {
            return _problems
                .OrderBy(p => p.Order)
                .ThenBy(p => p.Code, StringComparer.OrdinalIgnoreCase)
                .Select(p => new ProblemInfo
                {
                    Code = p.Code,
                    Title = p.Title,
                    Statement = p.Statement,
                    MaxScore = p.MaxScore,
                    TimeLimitSec = p.TimeLimitSec,
                    MemoryLimitMb = p.MemoryLimitMb,
                    Order = p.Order
                })
                .ToList();
        }
    }

    public ProblemInfo? GetProblem(string code)
    {
        lock (_lock)
        {
            return _problems.FirstOrDefault(p => p.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }

    public (bool Ok, string Error) UpsertProblem(ProblemInfo problem)
    {
        problem.Code = problem.Code.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(problem.Code))
            return (false, "Mã bài không được để trống.");
        if (problem.Code.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-'))
            return (false, "Mã bài chỉ được chứa chữ cái, số, _ hoặc -.");

        lock (_lock)
        {
            var existing = _problems.FirstOrDefault(p => p.Code.Equals(problem.Code, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.Title = string.IsNullOrWhiteSpace(problem.Title) ? problem.Code : problem.Title.Trim();
                existing.Statement = problem.Statement;
                existing.MaxScore = problem.MaxScore > 0 ? problem.MaxScore : 10.0;
                existing.TimeLimitSec = problem.TimeLimitSec > 0 ? problem.TimeLimitSec : 1.0;
                existing.MemoryLimitMb = problem.MemoryLimitMb > 0 ? problem.MemoryLimitMb : 256;
                existing.Order = problem.Order;
            }
            else
            {
                _problems.Add(new ProblemInfo
                {
                    Code = problem.Code,
                    Title = string.IsNullOrWhiteSpace(problem.Title) ? problem.Code : problem.Title.Trim(),
                    Statement = problem.Statement,
                    MaxScore = problem.MaxScore > 0 ? problem.MaxScore : 10.0,
                    TimeLimitSec = problem.TimeLimitSec > 0 ? problem.TimeLimitSec : 1.0,
                    MemoryLimitMb = problem.MemoryLimitMb > 0 ? problem.MemoryLimitMb : 256,
                    Order = problem.Order > 0 ? problem.Order : _problems.Count + 1
                });
            }
            SaveProblemsLocked();
            return (true, string.Empty);
        }
    }

    public bool DeleteProblem(string code)
    {
        lock (_lock)
        {
            var removed = _problems.RemoveAll(p => p.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed) SaveProblemsLocked();
            return removed;
        }
    }

    public int ClearAllProblems()
    {
        lock (_lock)
        {
            int count = _problems.Count;
            if (count > 0)
            {
                _problems.Clear();
                SaveProblemsLocked();
            }
            return count;
        }
    }

    public int ClearAllSubmissions()
    {
        lock (_lock)
        {
            int count = _latestSubmissions.Count;
            if (count > 0)
            {
                _latestSubmissions.Clear();
                SaveSubmissionsLocked();
            }
            return count;
        }
    }

    // --- Latest Submissions (1 per user per problem) ---
    public void SaveLatestSubmission(LatestSubmission submission)
    {
        lock (_lock)
        {
            _latestSubmissions[MakeKey(submission.Username, submission.ProblemCode)] = submission;
            SaveSubmissionsLocked();
        }
    }

    public LatestSubmission? GetLatestSubmission(string username, string problemCode)
    {
        lock (_lock)
        {
            return _latestSubmissions.TryGetValue(MakeKey(username, problemCode), out var sub)
                ? CloneSubmission(sub)
                : null;
        }
    }

    public List<LatestSubmission> GetUserSubmissions(string username)
    {
        lock (_lock)
        {
            return _latestSubmissions.Values
                .Where(s => s.Username.Equals(username, StringComparison.OrdinalIgnoreCase))
                .Select(CloneSubmission)
                .ToList();
        }
    }

    public List<LatestSubmission> GetAllLatestSubmissions()
    {
        lock (_lock)
        {
            return _latestSubmissions.Values.Select(CloneSubmission).ToList();
        }
    }

    public bool UpdateJudgeResult(string username, string problemCode, double score, string status, string log, DateTime judgedAt)
    {
        lock (_lock)
        {
            var key = MakeKey(username, problemCode);
            if (!_latestSubmissions.TryGetValue(key, out var sub))
            {
                // If judged directly in Themis (even without submitting via web), create a record so leaderboard syncs!
                sub = new LatestSubmission
                {
                    Username = username,
                    ProblemCode = problemCode.ToUpperInvariant(),
                    Language = "themis",
                    Code = "// Bài nộp trực tiếp qua Themis (không có mã nguồn trên Web)",
                    SubmittedAt = judgedAt
                };
                _latestSubmissions[key] = sub;
            }

            // Avoid unnecessary disk writes if unchanged
            if (sub.JudgedAt == judgedAt && sub.Score == score && sub.Status == status && sub.JudgeLog == log)
                return false;

            sub.Score = score;
            sub.Status = status;
            sub.JudgeLog = log;
            sub.JudgedAt = judgedAt;
            SaveSubmissionsLocked();
            return true;
        }
    }

    // --- Settings ---
    public ThemisSettings GetSettings()
    {
        lock (_lock)
        {
            return new ThemisSettings
            {
                ContestTitle = _settings.ContestTitle,
                SubmissionsDir = _settings.SubmissionsDir,
                LogsDir = _settings.LogsDir,
                TasksDir = _settings.TasksDir,
                NamingMode = _settings.NamingMode,
                SyncIntervalSeconds = _settings.SyncIntervalSeconds
            };
        }
    }

    public void UpdateSettings(ThemisSettings settings)
    {
        lock (_lock)
        {
            var subDir = settings.SubmissionsDir.Trim();
            var logsDir = settings.LogsDir.Trim();
            if (string.IsNullOrWhiteSpace(logsDir) && !string.IsNullOrWhiteSpace(subDir))
            {
                logsDir = Path.Combine(subDir, "Logs");
            }

            _settings = new ThemisSettings
            {
                ContestTitle = string.IsNullOrWhiteSpace(settings.ContestTitle) ? _settings.ContestTitle : settings.ContestTitle.Trim(),
                SubmissionsDir = subDir,
                LogsDir = logsDir,
                TasksDir = settings.TasksDir.Trim(),
                NamingMode = settings.NamingMode == "UserSubfolder" ? "UserSubfolder" : "BracketPrefix",
                SyncIntervalSeconds = Math.Clamp(settings.SyncIntervalSeconds, 1, 300)
            };
            SaveSettingsLocked();
        }
    }

    // --- Access Logs ---
    public void RecordAccess(string ip, string username, string path, bool allowed)
    {
        lock (_lock)
        {
            _recentAccessLogs.Add(new AccessLogEntry
            {
                Ip = ip,
                Username = username,
                Path = path,
                Allowed = allowed,
                Timestamp = DateTime.UtcNow
            });
            if (_recentAccessLogs.Count > 100)
            {
                _recentAccessLogs.RemoveRange(0, _recentAccessLogs.Count - 100);
            }
        }
    }

    public List<AccessLogEntry> GetRecentAccessLogs()
    {
        lock (_lock)
        {
            return _recentAccessLogs.AsEnumerable().Reverse().ToList();
        }
    }

    // --- Password Hashing (PBKDF2) ---
    public static string HashPassword(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
        return $"{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string storedHash)
    {
        var parts = storedHash.Split('.');
        if (parts.Length != 2) return false;
        try
        {
            byte[] salt = Convert.FromBase64String(parts[0]);
            byte[] expectedHash = Convert.FromBase64String(parts[1]);
            byte[] actualHash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 100_000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }
        catch
        {
            return false;
        }
    }

    // --- Helpers ---
    private void SaveUsersLocked() { Interlocked.Increment(ref _dataVersion); WriteJson(_usersFile, _users); }
    private void SaveProblemsLocked() { Interlocked.Increment(ref _dataVersion); WriteJson(_problemsFile, _problems); }
    private void SaveSubmissionsLocked() { Interlocked.Increment(ref _dataVersion); WriteJson(_submissionsFile, _latestSubmissions.Values.ToList()); }
    private void SaveSettingsLocked() => WriteJson(_settingsFile, _settings);

    private static T? ReadJson<T>(string path)
    {
        if (!File.Exists(path)) return default;
        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch
        {
            return default;
        }
    }

    private static void WriteJson<T>(string path, T data)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    private static UserAccount CloneUser(UserAccount u) => new()
    {
        Id = u.Id,
        Username = u.Username,
        FullName = u.FullName,
        PasswordHash = u.PasswordHash,
        Role = u.Role,
        IsActive = u.IsActive,
        CreatedAt = u.CreatedAt,
        LastLoginAt = u.LastLoginAt
    };

    private static LatestSubmission CloneSubmission(LatestSubmission s) => new()
    {
        Username = s.Username,
        ProblemCode = s.ProblemCode,
        Language = s.Language,
        Code = s.Code,
        SubmittedAt = s.SubmittedAt,
        Status = s.Status,
        Score = s.Score,
        JudgeLog = s.JudgeLog,
        JudgedAt = s.JudgedAt,
        ThemisFileName = s.ThemisFileName
    };
}
