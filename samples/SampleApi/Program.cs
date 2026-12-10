using Hangfire;
using Hangfire.InMemory;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<AppDb>(o =>
    o.UseSqlServer(builder.Configuration.GetConnectionString("Default") ?? "Server=.;Database=prod;"));
builder.Services.AddSingleton<IClock, SystemClock>();
// Odpowiednik AddHangfire(c => c.UseSqlServerStorage(cs z appsettings)): callback z konfiguracją storage aplikacji.
builder.Services.AddHangfire((sp, c) =>
{
    sp.GetService<IHangfireConfigProbe>()?.Called();
    c.UseInMemoryStorage();
});
builder.Services.AddHangfireServer();
builder.Services.AddScoped<ITodoJobs, TodoJobs>();
builder.Services.AddHttpClient();
builder.Services.AddAuthentication("Bearer").AddJwtBearer();
builder.Services.AddAuthorization();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/me", (System.Security.Claims.ClaimsPrincipal u) => u.Identity!.Name).RequireAuthorization();
app.MapGet("/admin", () => "secret").RequireAuthorization(p => p.RequireRole("Admin"));
app.MapGet("/rate", async (IHttpClientFactory f) =>
{
    var r = await f.CreateClient().GetAsync("https://api.rates.test/usd");
    return Results.Ok(new { status = (int)r.StatusCode, body = await r.Content.ReadAsStringAsync() });
});
app.MapPost("/pay", async (IHttpClientFactory f, TodoDto dto) =>
{
    var r = await f.CreateClient().PostAsJsonAsync("https://api.pay.test/charge", dto);
    return Results.StatusCode((int)r.StatusCode);
});

app.MapGet("/todos", (AppDb db) => db.Todos.AsNoTracking().ToListAsync());
app.MapPost("/todos", async (AppDb db, IClock clock, TodoDto dto) =>
{
    var t = new Todo { Title = dto.Title, CreatedAt = clock.Now };
    db.Todos.Add(t);
    await db.SaveChangesAsync();
    return Results.Created($"/todos/{t.Id}", t);
});

// Przetwarzanie w tle: Hangfire zmienia tytuł zadania na WIELKIE LITERY.
app.MapPost("/todos/{id:int}/shout", (int id, IBackgroundJobClient jobs) =>
{
    jobs.Enqueue<ITodoJobs>(x => x.Shout(id));
    return Results.Accepted();
});
app.MapPost("/todos/{id:int}/explode", (int id, IBackgroundJobClient jobs) =>
{
    jobs.Enqueue<ITodoJobs>(x => x.Explode(id));
    return Results.Accepted();
});

app.Run();

public record TodoDto(string Title);
public class Todo { public int Id { get; set; } public string Title { get; set; } = ""; public DateTime CreatedAt { get; set; } }
public class AppDb(DbContextOptions<AppDb> o) : DbContext(o) { public DbSet<Todo> Todos => Set<Todo>(); }
public interface IClock { DateTime Now { get; } }
public class SystemClock : IClock { public DateTime Now => DateTime.UtcNow; }

/// <summary>Pozwala testom sprawdzić, czy callback AddHangfire aplikacji został wykonany.</summary>
public interface IHangfireConfigProbe { void Called(); }

public interface ITodoJobs { Task Shout(int id); Task Explode(int id); }
public class TodoJobs(AppDb db) : ITodoJobs
{
    public async Task Shout(int id)
    {
        var t = await db.Todos.FindAsync(id) ?? throw new InvalidOperationException($"Brak zadania {id}");
        t.Title = t.Title.ToUpperInvariant();
        await db.SaveChangesAsync();
    }

    public Task Explode(int id) => throw new InvalidOperationException($"Boom {id}");
}

public partial class Program;
