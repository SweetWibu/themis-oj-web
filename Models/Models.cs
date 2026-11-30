namespace ThemisOJ.Models;

public sealed class UserAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string Role { get; set; } = "Contestant"; // "Admin" or "Contestant"
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
}

public sealed class ProblemInfo
{
    public string Code { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Statement { get; set; } = string.Empty;
    public double MaxScore { get; set; } = 10.0;
    public double TimeLimitSec { get; set; } = 1.0;
    public int MemoryLimitMb { get; set; } = 256;
    public int Order { get; set; } = 0;
}

public sealed class LatestSubmission
{
    public string Username { get; set; } = string.Empty;
    public string ProblemCode { get; set; } = string.Empty;
    public string Language { get; set; } = "cpp";
    public string Code { get; set; } = string.Empty;
    public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;
    public string Status { get; set; } = "Pending"; // Pending, AC, Partial, WA, CE, TLE, RTE, Judged
    public double? Score { get; set; }
    public string JudgeLog { get; set; } = string.Empty;
    public DateTime? JudgedAt { get; set; }
    public string ThemisFileName { get; set; } = string.Empty;
}

public sealed class ThemisSettings
{
    public string ContestTitle { get; set; } = "Kỳ Thi Lập Trình Thi Đấu (Themis OJ)";
    public string SubmissionsDir { get; set; } = @"C:\Themis\Submissions";
    public string LogsDir { get; set; } = @"C:\Themis\Logs";
    public string TasksDir { get; set; } = @"C:\Themis\Tasks";
    public string NamingMode { get; set; } = "BracketPrefix"; // BracketPrefix or UserSubfolder
    public int SyncIntervalSeconds { get; set; } = 2;
}

public sealed class AccessLogEntry
{
    public string Ip { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public bool Allowed { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
