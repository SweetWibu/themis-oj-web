using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using ThemisOJ.Models;
using ThemisOJ.Services;

var builder = WebApplication.CreateBuilder(args);

int port = builder.Configuration.GetValue("Server:Port", 5000);
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenAnyIP(port);
});

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "data", "keys")));

builder.Services.AddSingleton<RadminNetworkHelper>();
builder.Services.AddSingleton<DataStore>();
builder.Services.AddSingleton<RealtimeEventBus>();
builder.Services.AddSingleton<ThemisSyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ThemisSyncService>());

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "ThemisOJ.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

builder.Services.AddAuthorization();

var app = builder.Build();

// 1. Radmin VPN Network Restriction Middleware
app.Use(async (context, next) =>
{
    var netHelper = context.RequestServices.GetRequiredService<RadminNetworkHelper>();
    var store = context.RequestServices.GetRequiredService<DataStore>();
    var remoteIp = context.Connection.RemoteIpAddress;
    var ipStr = remoteIp is null ? "unknown" : RadminNetworkHelper.NormalizeIp(remoteIp).ToString();

    if (!netHelper.IsAllowed(remoteIp))
    {
        store.RecordAccess(ipStr, "-", context.Request.Path, allowed: false);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync($"""
            <!DOCTYPE html>
            <html lang="vi"><head><meta charset="utf-8"><title>403 - Truy cập bị từ chối</title></head>
            <body style="font-family:sans-serif;background:#0f172a;color:#f8fafc;display:flex;align-items:center;justify-content:center;height:100vh;margin:0">
              <div style="max-width:480px;padding:32px;background:#1e293b;border-radius:12px;border:1px solid #334155;text-align:center">
                <h1 style="color:#f87171;margin-top:0">403 - Chỉ cho phép mạng Radmin VPN</h1>
                <p>Địa chỉ IP của bạn (<b>{WebUtility.HtmlEncode(ipStr)}</b>) không nằm trong mạng Radmin VPN của máy chủ chấm bài.</p>
                <p style="color:#94a3b8;font-size:14px">Hãy kết nối vào cùng phòng Radmin VPN với giáo viên / chủ phòng rồi thử lại.</p>
              </div>
            </body></html>
            """);
        return;
    }

    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

// Record allowed API/page access for admin diagnostics
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api/admin/access-logs"))
    {
        var store = context.RequestServices.GetRequiredService<DataStore>();
        var ipStr = context.Connection.RemoteIpAddress is { } ip
            ? RadminNetworkHelper.NormalizeIp(ip).ToString()
            : "unknown";
        var user = context.User.Identity?.IsAuthenticated == true ? context.User.Identity.Name ?? "-" : "guest";
        if (context.Request.Path == "/" || context.Request.Path.StartsWithSegments("/api/auth") || context.Request.Path.StartsWithSegments("/api/submit"))
        {
            store.RecordAccess(ipStr, user, context.Request.Path, allowed: true);
        }
    }
    await next();
});

// ==================== AUTH ENDPOINTS ====================

app.MapPost("/api/auth/login", async (HttpContext ctx, DataStore store, LoginRequest req) =>
{
    var user = store.ValidateLogin(req.Username, req.Password);
    if (user is null)
    {
        return Results.Json(new { error = "Sai tên đăng nhập, mật khẩu hoặc tài khoản đã bị khóa." }, statusCode: 401);
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id),
        new(ClaimTypes.Name, user.Username),
        new("fullName", user.FullName),
        new(ClaimTypes.Role, user.Role)
    };

    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = true });

    return Results.Ok(new
    {
        user.Id,
        user.Username,
        user.FullName,
        user.Role
    });
});

app.MapPost("/api/auth/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/auth/me", (HttpContext ctx, DataStore store) =>
{
    if (ctx.User.Identity?.IsAuthenticated != true)
    {
        return Results.Unauthorized();
    }

    var username = ctx.User.Identity.Name ?? "";
    var user = store.GetUserByUsername(username);
    if (user is null || !user.IsActive)
    {
        return Results.Unauthorized();
    }

    return Results.Ok(new
    {
        user.Id,
        user.Username,
        user.FullName,
        user.Role
    });
});

app.MapPost("/api/auth/change-password", (HttpContext ctx, DataStore store, ChangePasswordRequest req) =>
{
    if (ctx.User.Identity?.IsAuthenticated != true) return Results.Unauthorized();
    var username = ctx.User.Identity.Name ?? "";
    var (ok, error) = store.ChangeOwnPassword(username, req.CurrentPassword, req.NewPassword);
    return ok ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
}).RequireAuthorization();

// ==================== CONTEST & PROBLEMS ====================

app.MapGet("/api/contest-info", (DataStore store, ThemisSyncService sync, RadminNetworkHelper net) =>
{
    var settings = store.GetSettings();
    var radminIps = RadminNetworkHelper.GetLocalRadminIps().Select(ip => ip.ToString()).ToList();
    return Results.Ok(new
    {
        settings.ContestTitle,
        EnforceRadminOnly = net.EnforceRadminOnly,
        RadminIps = radminIps,
        Port = port,
        sync.LastSyncAt,
        sync.LastSyncMessage
    });
});

app.MapGet("/api/problems", (HttpContext ctx, DataStore store, ThemisSyncService sync) =>
{
    var problems = store.GetAllProblems();
    var username = ctx.User.Identity?.Name;
    var userSubs = string.IsNullOrEmpty(username)
        ? new Dictionary<string, LatestSubmission>(StringComparer.OrdinalIgnoreCase)
        : store.GetUserSubmissions(username).ToDictionary(s => s.ProblemCode, StringComparer.OrdinalIgnoreCase);

    var result = problems.Select(p =>
    {
        userSubs.TryGetValue(p.Code, out var sub);
        return new
        {
            p.Code,
            p.Title,
            p.Statement,
            p.MaxScore,
            p.TimeLimitSec,
            p.MemoryLimitMb,
            p.Order,
            TestCount = sync.GetTestCount(p.Code),
            HasStatementFile = sync.FindStatementFile(p.Code) is not null,
            MyLatest = sub is null ? null : new
            {
                sub.Language,
                sub.Status,
                sub.Score,
                sub.SubmittedAt,
                sub.JudgedAt
            }
        };
    });

    return Results.Ok(result);
}).RequireAuthorization();

app.MapGet("/api/problems/{code}/statement-file", (string code, ThemisSyncService sync) =>
{
    var filePath = sync.FindStatementFile(code);
    if (filePath is null || !File.Exists(filePath))
        return Results.NotFound(new { error = "Không tìm thấy file đề bài trong thư mục Tasks." });

    var ext = Path.GetExtension(filePath).ToLowerInvariant();
    var contentType = ext switch
    {
        ".pdf" => "application/pdf",
        ".txt" => "text/plain; charset=utf-8",
        ".md" => "text/markdown; charset=utf-8",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        _ => "application/octet-stream"
    };
    return Results.File(filePath, contentType, Path.GetFileName(filePath));
}).RequireAuthorization();

app.MapGet("/api/problems/{code}/latest", (string code, HttpContext ctx, DataStore store) =>
{
    var username = ctx.User.Identity?.Name ?? "";
    var sub = store.GetLatestSubmission(username, code);
    if (sub is null)
    {
        return Results.Ok(new { exists = false });
    }

    return Results.Ok(new
    {
        exists = true,
        sub.ProblemCode,
        sub.Language,
        sub.Code,
        sub.Status,
        sub.Score,
        sub.JudgeLog,
        sub.SubmittedAt,
        sub.JudgedAt,
        sub.ThemisFileName
    });
}).RequireAuthorization();

app.MapPost("/api/submit", (HttpContext ctx, DataStore store, ThemisSyncService sync, RealtimeEventBus events, SubmitRequest req) =>
{
    var username = ctx.User.Identity?.Name ?? "";
    var problem = store.GetProblem(req.ProblemCode);
    if (problem is null)
    {
        return Results.BadRequest(new { error = $"Không tìm thấy mã bài '{req.ProblemCode}'." });
    }

    if (string.IsNullOrWhiteSpace(req.Code))
    {
        return Results.BadRequest(new { error = "Mã nguồn không được để trống." });
    }

    if (req.Code.Length > 512_000)
    {
        return Results.BadRequest(new { error = "Mã nguồn vượt quá giới hạn 500KB." });
    }

    var (ok, err, fileName) = sync.WriteSubmissionToThemis(username, problem.Code, req.Language, req.Code);
    if (!ok)
    {
        return Results.BadRequest(new { error = err });
    }

    var submission = new LatestSubmission
    {
        Username = username,
        ProblemCode = problem.Code,
        Language = req.Language.ToLowerInvariant(),
        Code = req.Code,
        SubmittedAt = DateTime.UtcNow,
        Status = "Pending",
        Score = null,
        JudgeLog = "Đã gửi bài cho Themis. Đang chờ kết quả chấm...",
        JudgedAt = null,
        ThemisFileName = fileName
    };

    store.SaveLatestSubmission(submission);
    events.Publish("submission-updated", System.Text.Json.JsonSerializer.Serialize(new
    {
        username,
        problemCode = problem.Code,
        status = submission.Status
    }));

    return Results.Ok(new
    {
        ok = true,
        exists = true,
        submission.ProblemCode,
        submission.Language,
        submission.Code,
        submission.Status,
        submission.Score,
        submission.JudgeLog,
        submission.SubmittedAt,
        submission.JudgedAt,
        submission.ThemisFileName
    });
}).RequireAuthorization();

// ==================== REALTIME SSE STREAM ====================

app.MapGet("/api/events", async (HttpContext ctx, RealtimeEventBus bus, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    var (clientId, reader) = bus.Subscribe();
    try
    {
        await ctx.Response.WriteAsync("event: connected\ndata: {}\n\n", ct);
        await ctx.Response.Body.FlushAsync(ct);

        await foreach (var evt in reader.ReadAllAsync(ct))
        {
            await ctx.Response.WriteAsync($"event: {evt.Type}\ndata: {evt.Data}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
        }
    }
    catch (OperationCanceledException) { }
    finally
    {
        bus.Unsubscribe(clientId);
    }
}).RequireAuthorization();

// ==================== LEADERBOARD (VERSION-CACHED) ====================

long cachedLbVersion = -1;
object? cachedLbPayload = null;
object lbCacheLock = new();

app.MapGet("/api/leaderboard", (DataStore store) =>
{
    var ver = store.DataVersion;
    lock (lbCacheLock)
    {
        if (cachedLbPayload is not null && cachedLbVersion == ver)
        {
            return Results.Ok(cachedLbPayload);
        }

        var rows = BuildLeaderboard(store, out var problems);
        cachedLbPayload = new
        {
            Problems = problems.Select(p => new { p.Code, p.Title, p.MaxScore }),
            Rows = rows
        };
        cachedLbVersion = ver;
        return Results.Ok(cachedLbPayload);
    }
}).RequireAuthorization();

app.MapGet("/api/leaderboard/csv", (DataStore store) =>
{
    var rows = BuildLeaderboard(store, out var problems);
    var sb = new StringBuilder();
    sb.Append("Hang,TaiKhoan,HoTen,TongDiem,SoBaiAC");
    foreach (var p in problems)
    {
        sb.Append(',').Append(p.Code);
    }
    sb.AppendLine();

    foreach (var row in rows)
    {
        sb.Append(row.Rank).Append(',')
          .Append(EscapeCsv(row.Username)).Append(',')
          .Append(EscapeCsv(row.FullName)).Append(',')
          .Append(row.TotalScore.ToString("0.##")).Append(',')
          .Append(row.AcCount);
        foreach (var p in problems)
        {
            row.Scores.TryGetValue(p.Code, out var cell);
            sb.Append(',').Append(cell?.Score?.ToString("0.##") ?? "");
        }
        sb.AppendLine();
    }

    var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    return Results.File(bytes, "text/csv; charset=utf-8", $"bang-xep-hang-{DateTime.Now:yyyyMMdd-HHmm}.csv");
}).RequireAuthorization();

// ==================== ADMIN ENDPOINTS ====================

var adminGroup = app.MapGroup("/api/admin").RequireAuthorization(policy => policy.RequireRole("Admin"));

adminGroup.MapGet("/users", (DataStore store) =>
{
    var users = store.GetAllUsers().Select(u => new
    {
        u.Id,
        u.Username,
        u.FullName,
        u.Role,
        u.IsActive,
        u.CreatedAt,
        u.LastLoginAt
    });
    return Results.Ok(users);
});

adminGroup.MapPost("/users", (DataStore store, CreateUserRequest req) =>
{
    var (ok, error, user) = store.CreateUser(req.Username, req.FullName, req.Password, req.Role ?? "Contestant");
    if (!ok) return Results.BadRequest(new { error });
    return Results.Ok(new { user!.Id, user.Username, user.FullName, user.Role, user.IsActive });
});

adminGroup.MapPost("/users/bulk", (DataStore store, BulkUsersRequest req) =>
{
    var lines = (req.Lines ?? string.Empty).Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
    int created = 0;
    var errors = new List<string>();

    foreach (var rawLine in lines)
    {
        var line = rawLine.Trim();
        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;

        var parts = line.Split([',', '\t', ';'], 3, StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            errors.Add($"Dòng sai định dạng: {line}");
            continue;
        }

        var username = parts[0];
        var password = parts[1];
        var fullName = parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2] : username;

        var (ok, err, _) = store.CreateUser(username, fullName, password, "Contestant");
        if (ok) created++;
        else errors.Add($"{username}: {err}");
    }

    return Results.Ok(new { created, errors });
});

adminGroup.MapPut("/users/{id}", (string id, DataStore store, UpdateUserRequest req) =>
{
    var (ok, error) = store.UpdateUser(id, req.FullName, req.Role, req.IsActive, req.NewPassword);
    return ok ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

adminGroup.MapDelete("/users/{id}", (string id, HttpContext ctx, DataStore store) =>
{
    var currentAdmin = ctx.User.Identity?.Name ?? "";
    var (ok, error) = store.DeleteUser(id, currentAdmin);
    return ok ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

adminGroup.MapPost("/problems", (DataStore store, RealtimeEventBus events, ProblemInfo req) =>
{
    var (ok, error) = store.UpsertProblem(req);
    if (ok) events.Publish("problems-updated");
    return ok ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error });
});

adminGroup.MapDelete("/problems/{code}", (string code, DataStore store, RealtimeEventBus events) =>
{
    if (!store.DeleteProblem(code)) return Results.NotFound();
    events.Publish("problems-updated");
    return Results.Ok(new { ok = true });
});

adminGroup.MapGet("/themis", (DataStore store, ThemisSyncService sync) =>
{
    var s = store.GetSettings();
    return Results.Ok(new
    {
        s.ContestTitle,
        s.SubmissionsDir,
        s.LogsDir,
        s.TasksDir,
        s.NamingMode,
        s.SyncIntervalSeconds,
        SubmissionsDirExists = !string.IsNullOrWhiteSpace(s.SubmissionsDir) && Directory.Exists(s.SubmissionsDir),
        LogsDirExists = !string.IsNullOrWhiteSpace(s.LogsDir) && Directory.Exists(s.LogsDir),
        TasksDirExists = !string.IsNullOrWhiteSpace(s.TasksDir) && Directory.Exists(s.TasksDir),
        sync.LastSyncAt,
        sync.LastSyncMessage
    });
});

adminGroup.MapPut("/themis", (DataStore store, ThemisSyncService sync, RealtimeEventBus events, ThemisSettings req) =>
{
    store.UpdateSettings(req);
    sync.RestartWatcher();
    var (_, syncMsg) = sync.SyncLogsNow(forceRescan: false);
    var (added, discovered) = sync.ScanProblemsFromTasksDir();
    if (added > 0) events.Publish("problems-updated");
    return Results.Ok(new
    {
        ok = true,
        addedProblems = added,
        discoveredProblems = discovered.Count,
        syncMessage = syncMsg
    });
});

adminGroup.MapGet("/browse-dirs", (string? path) =>
{
    if (string.IsNullOrWhiteSpace(path))
    {
        var drives = DriveInfo.GetDrives()
            .Where(d => d.IsReady)
            .Select(d => new { Name = d.Name, FullPath = d.RootDirectory.FullName })
            .ToList();
        return Results.Ok(new { current = "", parent = (string?)null, dirs = drives });
    }

    if (!Directory.Exists(path))
        return Results.BadRequest(new { error = $"Thư mục không tồn tại: {path}" });

    var parent = Directory.GetParent(path)?.FullName;
    var dirs = new List<object>();
    try
    {
        foreach (var dir in Directory.EnumerateDirectories(path).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.System) != 0) continue;
            dirs.Add(new { Name = info.Name, FullPath = info.FullName });
        }
    }
    catch
    {
        // Ignore restricted system folders
    }

    return Results.Ok(new { current = path, parent, dirs });
});

adminGroup.MapPost("/themis/sync", (ThemisSyncService sync) =>
{
    var (updated, msg) = sync.SyncLogsNow(forceRescan: true);
    return Results.Ok(new { updated, message = msg });
});

adminGroup.MapPost("/themis/scan-tasks", (ThemisSyncService sync, RealtimeEventBus events) =>
{
    var (added, discovered) = sync.ScanProblemsFromTasksDir();
    if (added > 0) events.Publish("problems-updated");
    return Results.Ok(new { added, discovered });
});

adminGroup.MapGet("/access-logs", (DataStore store) =>
{
    return Results.Ok(store.GetRecentAccessLogs());
});

adminGroup.MapPost("/reset/submissions", (DataStore store, ThemisSyncService sync, RealtimeEventBus events) =>
{
    int cleared = store.ClearAllSubmissions();
    int deletedFiles = sync.CleanThemisSubmissionFiles();
    events.Publish("judge-updated", "{\"bulk\":true}");
    return Results.Ok(new { ok = true, cleared, deletedFiles });
});

adminGroup.MapPost("/reset/problems", (DataStore store, RealtimeEventBus events) =>
{
    int cleared = store.ClearAllProblems();
    events.Publish("problems-updated");
    return Results.Ok(new { ok = true, cleared });
});

// Print startup info with Radmin IP
var radminIps = RadminNetworkHelper.GetLocalRadminIps();
Console.WriteLine("============================================================");
Console.WriteLine("  THEMIS OJ WEB SERVER STARTED");
Console.WriteLine($"  Local URL : http://localhost:{port}");
if (radminIps.Count > 0)
{
    foreach (var ip in radminIps)
    {
        Console.WriteLine($"  Radmin URL: http://{ip}:{port}");
    }
}
else
{
    Console.WriteLine("  Radmin VPN: Chua phat hien card mang Radmin (26.x.x.x).");
}
Console.WriteLine("  Tai khoan Admin mac dinh: admin / admin123");
Console.WriteLine("============================================================");

app.Run();

// ==================== HELPERS & DTOs ====================

static List<LeaderboardRow> BuildLeaderboard(DataStore store, out List<ProblemInfo> problems)
{
    problems = store.GetAllProblems();
    var users = store.GetAllUsers().Where(u => u.IsActive).ToList();
    var allSubs = store.GetAllLatestSubmissions();

    var userMap = users.ToDictionary(u => u.Username, StringComparer.OrdinalIgnoreCase);
    var subsByUser = allSubs
        .GroupBy(s => s.Username, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.ToDictionary(s => s.ProblemCode, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    // Include all contestants + any user who has submitted (even if judged directly in Themis)
    var allUsernames = new HashSet<string>(
        users.Where(u => u.Role == "Contestant").Select(u => u.Username),
        StringComparer.OrdinalIgnoreCase);
    foreach (var u in subsByUser.Keys)
    {
        allUsernames.Add(u);
    }

    var rows = new List<LeaderboardRow>();
    foreach (var uname in allUsernames)
    {
        userMap.TryGetValue(uname, out var userObj);
        // Hide Admin from leaderboard unless they actually submitted something
        if (userObj?.Role == "Admin" && !subsByUser.ContainsKey(uname)) continue;

        subsByUser.TryGetValue(uname, out var userSubs);
        var scores = new Dictionary<string, LeaderboardCell>(StringComparer.OrdinalIgnoreCase);
        double totalScore = 0;
        int acCount = 0;
        DateTime? lastActivity = null;

        foreach (var p in problems)
        {
            if (userSubs is not null && userSubs.TryGetValue(p.Code, out var sub))
            {
                double sc = sub.Score ?? 0.0;
                if (sub.Score.HasValue) totalScore += sc;
                if (sub.Status == "AC") acCount++;
                if (lastActivity is null || sub.SubmittedAt > lastActivity) lastActivity = sub.SubmittedAt;

                scores[p.Code] = new LeaderboardCell(sub.Score, sub.Status);
            }
        }

        rows.Add(new LeaderboardRow
        {
            Username = userObj?.Username ?? uname,
            FullName = userObj?.FullName ?? uname,
            TotalScore = Math.Round(totalScore, 2),
            AcCount = acCount,
            LastSubmittedAt = lastActivity,
            Scores = scores
        });
    }

    rows = rows
        .OrderByDescending(r => r.TotalScore)
        .ThenByDescending(r => r.AcCount)
        .ThenBy(r => r.LastSubmittedAt ?? DateTime.MaxValue)
        .ThenBy(r => r.Username, StringComparer.OrdinalIgnoreCase)
        .ToList();

    for (int i = 0; i < rows.Count; i++)
    {
        if (i > 0 && Math.Abs(rows[i].TotalScore - rows[i - 1].TotalScore) < 1e-6 && rows[i].AcCount == rows[i - 1].AcCount)
        {
            rows[i].Rank = rows[i - 1].Rank;
        }
        else
        {
            rows[i].Rank = i + 1;
        }
    }

    return rows;
}

static string EscapeCsv(string s)
{
    if (s.Contains(',') || s.Contains('"') || s.Contains('\n'))
    {
        return $"\"{s.Replace("\"", "\"\"")}\"";
    }
    return s;
}

sealed record LoginRequest(string Username, string Password);
sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);
sealed record SubmitRequest(string ProblemCode, string Language, string Code);
sealed record CreateUserRequest(string Username, string FullName, string Password, string? Role);
sealed record BulkUsersRequest(string Lines);
sealed record UpdateUserRequest(string? FullName, string? Role, bool? IsActive, string? NewPassword);

sealed record LeaderboardCell(double? Score, string Status);

sealed class LeaderboardRow
{
    public int Rank { get; set; }
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public double TotalScore { get; set; }
    public int AcCount { get; set; }
    public DateTime? LastSubmittedAt { get; set; }
    public Dictionary<string, LeaderboardCell> Scores { get; set; } = new();
}
