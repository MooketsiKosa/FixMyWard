using System.Globalization;
using System.Security.Claims;
using FixMyWard;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var data = Path.Combine(builder.Environment.ContentRootPath, "data");
var uploads = Path.Combine(data, "uploads");
Directory.CreateDirectory(uploads);
builder.Services.AddDbContext<Db>((sp, o) => o.UseSqlServer(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Default"), s => s.EnableRetryOnFailure()));
builder.Services.AddHostedService<NotificationSender>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = c.RequestServices.GetRequiredService<IConfiguration>().GetValue("AuthLimit", 10), Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Events.OnValidatePrincipal = async c =>
    {
        var db = c.HttpContext.RequestServices.GetRequiredService<Db>();
        var user = await db.Users.FindAsync(int.Parse(c.Principal!.FindFirstValue(ClaimTypes.NameIdentifier)!));
        if (user == null || !c.Principal!.IsInRole(user.Role) || c.Principal.FindFirstValue("dept") != (user.Department ?? "")) c.RejectPrincipal();
    };
    o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorization();
var app = builder.Build();
var hasher = new PasswordHasher<User>();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<Db>();
    db.Database.EnsureCreated();
    var pw = app.Configuration["DemoPassword"] ?? (app.Environment.IsDevelopment() ? "Demo123!" : null);
    if (pw != null && !db.Users.Any(u => u.Role != "Resident"))
    {
        foreach (var (email, role, dept) in new (string, string, string?)[] {
            ("roads@demo.za", "Staff", "Roads"), ("water@demo.za", "Staff", "Water"),
            ("power@demo.za", "Staff", "Electricity"), ("waste@demo.za", "Staff", "Waste"),
            ("supervisor@demo.za", "Supervisor", null), ("admin@demo.za", "Admin", null) })
        {
            var u = new User { Email = email, Role = role, Department = dept };
            u.PasswordHash = hasher.HashPassword(u, pw);
            db.Users.Add(u);
        }
        db.SaveChanges();
    }
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

static int Uid(ClaimsPrincipal p) => int.Parse(p.FindFirstValue(ClaimTypes.NameIdentifier)!);
static IResult Bad(string m) => Results.Problem(m, statusCode: 400);
static IQueryable<Report> Scope(Db db, ClaimsPrincipal p) =>
    p.IsInRole("Supervisor") ? db.Reports :
    p.IsInRole("Staff") ? db.Reports.Where(r => r.Department == p.FindFirstValue("dept")) :
    db.Reports.Where(r => r.ResidentId == Uid(p));
static object View(Report r) => new
{
    r.Id, r.Reference, r.Category, r.Department, r.Description, r.Lat, r.Lng, r.CreatedAt,
    Status = r.Status.ToString(), HasPhoto = r.Photo != null,
    Priority = Rules.Priority(r.Category, r.CreatedAt, DateTime.UtcNow),
    History = r.History.OrderBy(h => h.At).Select(h => new { Status = h.Status.ToString(), h.Note, h.At })
};

Task SignIn(HttpContext c, User u) => c.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(new[] {
    new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()), new Claim(ClaimTypes.Role, u.Role),
    new Claim("dept", u.Department ?? "") }, CookieAuthenticationDefaults.AuthenticationScheme)));

app.MapPost("/api/register", async (Login x, Db db, HttpContext c) =>
{
    var email = (x.Email ?? "").Trim().ToLowerInvariant();
    if (!email.Contains('@') || (x.Password?.Length ?? 0) < 8) return Bad("Use a valid email and at least 8 characters for the password.");
    if (await db.Users.AnyAsync(u => u.Email == email)) return Bad("That email is already registered.");
    var user = new User { Email = email };
    user.PasswordHash = hasher.HashPassword(user, x.Password!);
    db.Add(user); await db.SaveChangesAsync(); await SignIn(c, user);
    return Results.Ok(new { user.Role });
}).RequireRateLimiting("auth");
app.MapPost("/api/login", async (Login x, Db db, HttpContext c) =>
{
    var email = (x.Email ?? "").Trim().ToLowerInvariant();
    var user = await db.Users.SingleOrDefaultAsync(u => u.Email == email);
    if (user == null || hasher.VerifyHashedPassword(user, user.PasswordHash, x.Password ?? "") == PasswordVerificationResult.Failed)
        return Bad("Email or password is incorrect.");
    await SignIn(c, user);
    return Results.Ok(new { user.Role });
}).RequireRateLimiting("auth");
app.MapPost("/api/logout", async (HttpContext c) => { await c.SignOutAsync(); return Results.Ok(); });
app.MapGet("/api/me", (ClaimsPrincipal p) => new { role = p.FindFirstValue(ClaimTypes.Role) });

app.MapPost("/api/reports", async (HttpRequest req, Db db, ClaimsPrincipal p) =>
{
    if (!req.HasFormContentType) return Bad("Send the report as a form.");
    var f = await req.ReadFormAsync();
    var category = f["category"].ToString();
    var text = f["description"].ToString().Trim();
    if (!Rules.Categories.TryGetValue(category, out var dept)) return Bad("Choose a category.");
    if (text.Length is < 10 or > 1000) return Bad("Description must be 10 to 1000 characters.");
    if (!double.TryParse(f["lat"], CultureInfo.InvariantCulture, out var lat) ||
        !double.TryParse(f["lng"], CultureInfo.InvariantCulture, out var lng) || !Rules.ValidLocation(lat, lng))
        return Bad("Click the map to pick a location in South Africa.");

    string? photo = null;
    if (f.Files.GetFile("photo") is { Length: > 0 } file)
    {
        if (file.Length > 2_000_000) return Bad("Photo must be under 2 MB.");
        using var ms = new MemoryStream(); await file.CopyToAsync(ms);
        var ext = Rules.ImageExtension(ms.ToArray());
        if (ext == null) return Bad("Photo must be a JPG or PNG.");
        photo = Guid.NewGuid().ToString("N") + ext;
        await File.WriteAllBytesAsync(Path.Combine(uploads, photo), ms.ToArray());
    }

    var open = await db.Reports.Where(r => r.Category == category && r.Status < Status.Resolved).ToListAsync();
    var duplicate = open.Any(r => Rules.Metres(lat, lng, r.Lat, r.Lng) <= 50);
    var report = new Report { Reference = "FMW-" + Guid.NewGuid().ToString("N")[..10].ToUpper(), ResidentId = Uid(p),
        Category = category, Department = dept, Description = text, Lat = lat, Lng = lng, Photo = photo };
    report.History.Add(new History { ByUserId = Uid(p), Status = Status.Submitted, Note = duplicate ? "Possible duplicate within 50 m" : "Report received" });
    db.Add(report); await db.SaveChangesAsync();
    return Results.Ok(new { report.Reference, possibleDuplicate = duplicate });
}).RequireAuthorization(a => a.RequireRole("Resident"));

app.MapGet("/api/reports", async (Db db, ClaimsPrincipal p) =>
    (await Scope(db, p).Include(r => r.History).OrderByDescending(r => r.CreatedAt).Take(200).ToListAsync()).Select(View))
    .RequireAuthorization();

app.MapPost("/api/reports/{id:int}/status", async (int id, Move x, Db db, ClaimsPrincipal p) =>
{
    var r = await Scope(db, p).SingleOrDefaultAsync(r => r.Id == id);
    if (r == null) return Results.NotFound();
    if (!Enum.TryParse<Status>(x.Status, out var to) || !Rules.CanMove(r.Status, to)) return Bad("That status change is not allowed.");
    var note = (x.Note ?? "").Trim();
    if (note.Length is 0 or > 300) return Bad("Add a note of up to 300 characters.");
    r.Status = to;
    r.ResolvedAt = to == Status.InProgress ? null : to == Status.Resolved ? DateTime.UtcNow : r.ResolvedAt;
    db.Add(new History { ReportId = r.Id, Status = to, Note = note, ByUserId = Uid(p) });
    db.Add(new Notification { UserId = r.ResidentId, Message = $"{r.Reference} is now {to}: {note}" });
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateConcurrencyException) { return Results.Conflict(); }
    return Results.Ok();
}).RequireAuthorization(a => a.RequireRole("Staff", "Supervisor"));

app.MapGet("/api/reports/{id:int}/photo", async (int id, Db db, ClaimsPrincipal p) =>
{
    var r = await Scope(db, p).SingleOrDefaultAsync(r => r.Id == id);
    return r?.Photo == null ? Results.NotFound()
        : Results.File(Path.Combine(uploads, r.Photo), r.Photo.EndsWith(".png") ? "image/png" : "image/jpeg");
}).RequireAuthorization();

app.MapGet("/api/track/{reference}", async (string reference, Db db) =>
{
    var r = await db.Reports.Include(r => r.History).SingleOrDefaultAsync(r => r.Reference == reference.ToUpper());
    return r == null ? Results.NotFound() : Results.Ok(new { r.Reference, r.Category, Status = r.Status.ToString(),
        History = r.History.OrderBy(h => h.At).Select(h => new { Status = h.Status.ToString(), h.At }) });
});

app.MapGet("/api/stats", async (Db db) =>
{
    var all = await db.Reports.ToListAsync();
    var done = all.Where(r => r.ResolvedAt != null).ToList();
    return Results.Ok(new {
        open = all.Count(r => r.Status < Status.Resolved),
        overdue = all.Count(r => r.Status < Status.Resolved && (DateTime.UtcNow - r.CreatedAt).TotalDays > 7),
        averageHoursToResolve = done.Count == 0 ? 0 : Math.Round(done.Average(r => (r.ResolvedAt!.Value - r.CreatedAt).TotalHours), 1),
        openByDepartment = all.Where(r => r.Status < Status.Resolved).GroupBy(r => r.Department).ToDictionary(g => g.Key, g => g.Count())
    });
}).RequireAuthorization(a => a.RequireRole("Supervisor"));

app.MapGet("/api/notifications", async (Db db, ClaimsPrincipal p) =>
{
    var id = Uid(p);
    return await db.Notifications.Where(n => n.UserId == id).OrderByDescending(n => n.CreatedAt).Take(20)
        .Select(n => new { n.Message, n.CreatedAt }).ToListAsync();
}).RequireAuthorization();

// Public map: coordinates rounded to about 100 m, no descriptions or people.
app.MapGet("/api/map", async (Db db) =>
    (await db.Reports.Where(r => r.Status != Status.Closed).ToListAsync())
    .Select(r => new { r.Category, Status = r.Status.ToString(), Lat = Math.Round(r.Lat, 3), Lng = Math.Round(r.Lng, 3) }));

app.MapGet("/api/users", async (Db db) => await db.Users.Select(u => new { u.Id, u.Email, u.Role, u.Department }).ToListAsync())
    .RequireAuthorization(a => a.RequireRole("Admin"));
app.MapPut("/api/users/{id:int}", async (int id, RoleChange x, Db db, ClaimsPrincipal p) =>
{
    if (id == Uid(p)) return Bad("You cannot change your own role.");
    if (x.Role is not ("Resident" or "Staff" or "Supervisor" or "Admin")) return Bad("Unknown role.");
    if (x.Role == "Staff" && !Rules.Categories.Values.Contains(x.Department ?? "")) return Bad("Staff need a valid department.");
    var user = await db.Users.FindAsync(id);
    if (user == null) return Results.NotFound();
    user.Role = x.Role; user.Department = x.Role == "Staff" ? x.Department : null;
    await db.SaveChangesAsync();
    return Results.Ok();
}).RequireAuthorization(a => a.RequireRole("Admin"));

app.MapGet("/health", async (Db db) => await db.Database.CanConnectAsync() ? Results.Ok("Healthy") : Results.StatusCode(503));

app.Run();
record Login(string? Email, string? Password);
record Move(string? Status, string? Note);
record RoleChange(string? Role, string? Department);
public partial class Program { }
