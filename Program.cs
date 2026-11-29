using KuwentoLex;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHttpClient<Llm>(c => c.Timeout = TimeSpan.FromSeconds(120));
builder.Services.AddHttpClient<Search>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<Jobs>();
builder.Services.AddTransient<Pipeline>();

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

// Start (o NEXT LESSON): pareho lang ito. Ang Day number ay awtomatikong kinukuwenta.
app.MapPost("/api/jobs", (JobReq req, Jobs jobs) =>
{
    var topic = (req.Topic ?? "").Trim();
    if (topic.Length < 2) return Results.BadRequest(new { error = "Mag-type muna ng topic." });
    var job = new Job(topic);
    jobs.All[job.Id] = job;
    _ = Task.Run(async () =>
    {
        try
        {
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<Pipeline>().RunAsync(job);
        }
        catch (Exception e) // e.g. a service failed to build: show it instead of hanging on "pending"
        {
            app.Logger.LogError(e, "Pipeline could not start");
            job.Status = "failed";
            job.Error = e.Message;
        }
    });
    return Results.Ok(new { id = job.Id });
});

app.MapGet("/api/jobs/{id}", (string id, Jobs jobs) =>
    jobs.All.TryGetValue(id, out var j) ? Results.Ok(j) : Results.NotFound());

app.MapGet("/api/lessons", (Store s) =>
    s.All().OrderByDescending(l => l.Created).Select(l => new { l.Id, l.Topic, l.Day, l.Title }));

app.MapGet("/api/lessons/{id}", (string id, Store s) =>
    s.All().FirstOrDefault(l => l.Id == id) is { } l ? Results.Ok(l) : Results.NotFound());

// Diagnostics: open http://localhost:5080/api/models to see which models your keys can use
app.MapGet("/api/models", async (Llm llm) => await llm.ListModelsAsync());

app.MapGet("/api/progress", (Store s) =>
{
    var blocks = s.All().GroupBy(l => l.Topic, StringComparer.OrdinalIgnoreCase).Select(g =>
        $"Topic: {g.Key}\n  Completed: " +
        string.Join("; ", g.OrderBy(l => l.Day).Select(l => $"Day {l.Day} - {l.Title}")) +
        $"\n  Next recommended: Day {g.Count() + 1}");
    return Results.Text(blocks.Any() ? string.Join("\n\n", blocks) : "Wala pang lesson.");
});

app.Run("http://localhost:5080");

record JobReq(string? Topic);
