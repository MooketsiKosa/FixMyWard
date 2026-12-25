using Microsoft.EntityFrameworkCore;
namespace FixMyWard;

public enum Status { Submitted, Acknowledged, Assigned, InProgress, Resolved, Closed }

public class User { public int Id { get; set; } public string Email { get; set; } = ""; public string PasswordHash { get; set; } = ""; public string Role { get; set; } = "Resident"; public string? Department { get; set; } }
public class History { public int Id { get; set; } public int ReportId { get; set; } public Status Status { get; set; } public string Note { get; set; } = ""; public int ByUserId { get; set; } public DateTime At { get; set; } = DateTime.UtcNow; }
public class Notification { public int Id { get; set; } public int UserId { get; set; } public string Message { get; set; } = ""; public DateTime CreatedAt { get; set; } = DateTime.UtcNow; public DateTime? SentAt { get; set; } }
public class Report
{
    public int Id { get; set; }
    public string Reference { get; set; } = "";
    public int ResidentId { get; set; }
    public string Category { get; set; } = "";
    public string Department { get; set; } = "";
    public string Description { get; set; } = "";
    public double Lat { get; set; }
    public double Lng { get; set; }
    public string? Photo { get; set; }
    public Status Status { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? ResolvedAt { get; set; }
    public List<History> History { get; set; } = new();
}

public class Db(DbContextOptions<Db> o) : DbContext(o)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<Notification> Notifications => Set<Notification>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>().HasIndex(u => u.Email).IsUnique();
        b.Entity<Report>().HasIndex(r => r.Reference).IsUnique();
        b.Entity<Report>().Property(r => r.Status).IsConcurrencyToken();
    }
}

public static class Rules
{
    public static readonly Dictionary<string, string> Categories = new()
    { ["Pothole"] = "Roads", ["Water leak"] = "Water", ["Streetlight"] = "Electricity", ["Illegal dumping"] = "Waste" };

    public static bool CanMove(Status from, Status to) =>
        to == from + 1 || (from == Status.Resolved && to == Status.InProgress);

    public static bool ValidLocation(double lat, double lng) => lat is >= -35 and <= -22 && lng is >= 16 and <= 33;

    public static double Metres(double lat1, double lng1, double lat2, double lng2)
    {
        static double R(double d) => d * Math.PI / 180;
        var a = Math.Pow(Math.Sin(R(lat2 - lat1) / 2), 2) + Math.Cos(R(lat1)) * Math.Cos(R(lat2)) * Math.Pow(Math.Sin(R(lng2 - lng1) / 2), 2);
        return 2 * 6371000 * Math.Asin(Math.Sqrt(a));
    }

    public static string Priority(string category, DateTime created, DateTime now) =>
        category == "Water leak" || (now - created).TotalDays > 7 ? "High" : "Normal";

    public static string? ImageExtension(byte[] b) =>
        b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ? ".jpg" :
        b.Length > 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ? ".png" : null;
}

public class NotificationSender(IServiceScopeFactory scopes, ILogger<NotificationSender> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stop))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<Db>();
                foreach (var n in await db.Notifications.Where(n => n.SentAt == null).Take(50).ToListAsync(stop))
                {
                    // Demo delivery: replace this log line with a real email provider.
                    log.LogInformation("Notify user {UserId}: {Message}", n.UserId, n.Message);
                    n.SentAt = DateTime.UtcNow;
                }
                await db.SaveChangesAsync(stop);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError(e, "Notification run failed"); }
        }
    }
}
