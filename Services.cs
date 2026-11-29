using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;

namespace KuwentoLex;

public record Lesson(string Id, string Topic, int Day, string Title, string Markdown, DateTime Created);
public record Source(string Title, string Url, string Snippet);

public class Evidence
{
    public string Claim { get; set; } = "";
    public string Status { get; set; } = "UNVERIFIED";
    public List<int> Sources { get; set; } = new();
    public string Why { get; set; } = "";
}

public class PhaseState
{
    public string Name { get; set; } = "";
    public string Status { get; set; } = "pending"; // pending | running | done | failed
    public string Note { get; set; } = "";
}

public class Job
{
    public static readonly string[] Names =
        { "Understand", "Research", "Verify", "Story & lesson", "Vocabulary & visual", "Quiz", "Assemble & save" };

    public Job(string topic)
    {
        Topic = topic;
        Phases = Names.Select(n => new PhaseState { Name = n }).ToList();
    }
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Topic { get; }
    public int Day { get; set; }
    public string Status { get; set; } = "running";
    public string? Error { get; set; }
    public List<PhaseState> Phases { get; }
    public Lesson? Result { get; set; }
}

public class Jobs { public ConcurrentDictionary<string, Job> All { get; } = new(); }

public class ProviderCfg
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string KeyEnv { get; set; } = "";   // pangalan ng environment variable (optional)
    public string ApiKey { get; set; } = "";   // o ilagay ang key mismo dito (optional)
    public string Model { get; set; } = "";
    public string FallbackModel { get; set; } = ""; // optional: gagamitin kapag naubos ang retries ng Model
}

// Lessons are saved in data/lessons.json
public class Store
{
    readonly object gate = new();
    readonly string path;
    readonly List<Lesson> items;

    public Store(IHostEnvironment env, IConfiguration cfg)
    {
        var dir = Path.Combine(env.ContentRootPath, "data");
        Directory.CreateDirectory(dir);
        path = Path.Combine(dir, cfg.GetValue<bool>("DryRun") ? "lessons.dryrun.json" : "lessons.json");
        items = Load();
    }

    // Empty or damaged file -> start fresh (damaged file is kept as .bad).
    List<Lesson> Load()
    {
        if (!File.Exists(path)) return new();
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return new();
        try { return JsonSerializer.Deserialize<List<Lesson>>(text) ?? new(); }
        catch (JsonException) { File.Copy(path, path + ".bad", true); return new(); }
    }

    public List<Lesson> All() { lock (gate) return items.ToList(); }

    public void Add(Lesson l)
    {
        lock (gate)
        {
            items.Add(l);
            var tmp = path + ".tmp"; // write then swap, so a crash cannot leave a half-written file
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, true);
        }
    }
}

// Provider router: tries providers in order; on error or rate limit, moves to the next.
public class Llm(HttpClient http, IConfiguration cfg, ILogger<Llm> log)
{
    readonly List<ProviderCfg> providers = cfg.GetSection("Providers").Get<List<ProviderCfg>>() ?? new();
    readonly Dictionary<string, string[]> roles = cfg.GetSection("Roles").Get<Dictionary<string, string[]>>() ?? new();

    static string Short(string s, int n) { s = s.Replace("\n", " ").Replace("\r", ""); return s.Length <= n ? s : s[..n] + "..."; }

    static string? KeyOf(ProviderCfg p) =>
        !string.IsNullOrWhiteSpace(p.ApiKey) ? p.ApiKey
        : string.IsNullOrWhiteSpace(p.KeyEnv) ? null : Environment.GetEnvironmentVariable(p.KeyEnv);

    bool HasKey(string name) => providers.FirstOrDefault(x => x.Name == name) is { } p && !string.IsNullOrWhiteSpace(KeyOf(p));


    // Sample replies for DryRun mode: same shape the pipeline expects, no network.
    static string Canned(string prompt)
    {
        if (prompt.Contains("Plan ONLY"))
            return """{"title":"Dry Run Lesson","objective":"Check that the app works end to end.","concepts":["Pipeline","Provider router"],"queries":["dry run query"]}""";
        if (prompt.Contains("Extract up to 8"))
            return """[{"claim":"Sample claim A.","sources":[1]},{"claim":"Sample claim B.","sources":[1,2]}]""";
        if (prompt.Contains("independent fact-checker"))
            return """[{"claim":"Sample claim A.","status":"SUPPORTED","sources":[1],"why":"Dry run sample."},{"claim":"Sample claim B.","status":"CONFIRMED","sources":[1,2],"why":"Dry run sample."}]""";
        if (prompt.Contains("### 5. Visual"))
            return """
### 5. Visual Explanation
```mermaid
flowchart LR
  A[Topic] --> B[Research]
  B --> C[Verify]
  C --> D[Lesson]
```
Sample diagram.

### 7. English–Tagalog Dictionary
**Maintain**
- Simple English: To keep something working properly.
- Tagalog: Panatilihin.
- English example: We must maintain the database.
- Tagalog explanation: Kailangan nating panatilihing maayos ang database.
""";
        if (prompt.Contains("### 9. Knowledge"))
            return """
### 9. Knowledge Check
1. (Recall) Sample question?
2. (Understanding) Explain it in your own words.
3. (Application) Use it in a small situation.

### 10. Today's Challenge
Sample exercise. Hint: start small.
""";
        return """
### 1. Today's Mission
Sample mission. Ito ay sample lang.

### 2. The Story
Sample story. Isang sample na kuwento.

### 3. What Actually Happened?
Sample explanation.

### 4. Concept Breakdown
Sample breakdown.

### 6. Real-World Example
```csharp
Console.WriteLine("Hello");
```
Expected output: Hello

### 8. Common Mistakes
Sample mistakes.

### 13. Next Episode
Sample preview.
""";
    }

    // Diagnostics: asks each provider which model IDs your key can use (GET {BaseUrl}/models).
    public async Task<Dictionary<string, object>> ListModelsAsync()
    {
        var result = new Dictionary<string, object>();
        foreach (var p in providers)
        {
            var key = KeyOf(p);
            if (string.IsNullOrWhiteSpace(key)) { result[p.Name] = "walang API key"; continue; }
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Get, p.BaseUrl.TrimEnd('/') + "/models");
                req.Headers.Authorization = new("Bearer", key);
                using var res = await http.SendAsync(req);
                var body = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode) { result[p.Name] = $"HTTP {(int)res.StatusCode} {Short(body, 300)}"; continue; }
                using var doc = JsonDocument.Parse(body);
                result[p.Name] = doc.RootElement.GetProperty("data").EnumerateArray()
                    .Select(m => m.GetProperty("id").GetString() ?? "")
                    .Where(x => x != "")
                    .Select(x => x.StartsWith("models/") ? x[7..] : x)
                    .OrderBy(x => x).ToList();
            }
            catch (Exception e) { result[p.Name] = e.Message; }
        }
        return result;
    }

    static readonly int[] Transient = { 408, 429, 500, 502, 503, 504 };

    // Per provider: retry temporary errors (429/5xx) with waiting, then the fallback model, then the next provider.
    public async Task<(string Text, string Provider)> AskAsync(string role, string system, string user, string? avoid = null)
    {
        if (cfg.GetValue<bool>("DryRun")) return (Canned(user), "dry-run");
        var order = (roles.GetValueOrDefault(role) ?? providers.Select(p => p.Name).ToArray()).ToList();
        // Independent verifier: avoid the `avoid` provider, but only if another provider has a key.
        if (avoid != null && order.Any(n => n != avoid && HasKey(n))) order = order.Where(n => n != avoid).ToList();
        var errors = new List<string>();
        var attempts = Math.Max(1, cfg.GetValue<int?>("Retries") ?? 4);

        foreach (var name in order)
        {
            var p = providers.FirstOrDefault(x => x.Name == name);
            var key = p is null ? null : KeyOf(p);
            if (p is null || string.IsNullOrWhiteSpace(key)) { log.LogWarning("Skip {Provider}: walang API key", name); errors.Add($"{name}: walang API key"); continue; }

            var models = new List<string> { p.Model };
            if (!string.IsNullOrWhiteSpace(p.FallbackModel)) models.Add(p.FallbackModel);

            foreach (var model in models)
            {
                for (var attempt = 1; attempt <= attempts; attempt++)
                {
                    try
                    {
                        var url = p.BaseUrl.TrimEnd('/') + "/chat/completions";
                        log.LogInformation("-> {Provider} POST {Url} model={Model} attempt {Attempt}/{Max} prompt={Chars} chars", name, url, model, attempt, attempts, user.Length);
                        var sw = Stopwatch.StartNew();
                        using var req = new HttpRequestMessage(HttpMethod.Post, url);
                        req.Headers.Authorization = new("Bearer", key);
                        req.Content = JsonContent.Create(new
                        {
                            model,
                            temperature = 0.4,
                            messages = new object[]
                            {
                                new { role = "system", content = system },
                                new { role = "user", content = user }
                            }
                        });
                        using var res = await http.SendAsync(req);
                        var body = await res.Content.ReadAsStringAsync();
                        var code = (int)res.StatusCode;

                        if (res.IsSuccessStatusCode)
                        {
                            using var doc = JsonDocument.Parse(body);
                            var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
                            if (string.IsNullOrWhiteSpace(text)) { errors.Add($"{name}/{model}: empty reply"); break; }
                            log.LogInformation("<- {Provider} OK in {Ms} ms, reply={Chars} chars", name, sw.ElapsedMilliseconds, text.Length);
                            return (text, name);
                        }

                        log.LogWarning("<- {Provider} HTTP {Status} in {Ms} ms: {Body}", name, code, sw.ElapsedMilliseconds, Short(body, 500));
                        if (!Transient.Contains(code) || attempt == attempts)
                        {
                            errors.Add($"{name}/{model}: HTTP {code} {Short(body, 200)}");
                            break; // next model, then next provider
                        }
                        var wait = res.Headers.RetryAfter?.Delta
                                   ?? TimeSpan.FromSeconds(Math.Min(30, 3 * Math.Pow(2, attempt - 1)) + Random.Shared.NextDouble());
                        if (wait > TimeSpan.FromSeconds(60)) wait = TimeSpan.FromSeconds(60);
                        log.LogInformation("Temporary error. Waiting {Sec:F1}s before retry...", wait.TotalSeconds);
                        await Task.Delay(wait);
                    }
                    catch (Exception e)
                    {
                        log.LogError(e, "{Provider}/{Model} failed", name, model);
                        errors.Add($"{name}/{model}: {e.Message}");
                        break;
                    }
                }
            }
        }
        throw new InvalidOperationException("Lahat ng provider ay pumalya: " + string.Join("; ", errors));
    }
}

// Web search (Tavily free tier). Without a key, the lesson is labeled UNVERIFIED.
public class Search(HttpClient http, IConfiguration cfg, ILogger<Search> log)
{
    string? Key => cfg["Search:ApiKey"] is { Length: > 0 } k ? k
        : Environment.GetEnvironmentVariable(cfg["Search:KeyEnv"] ?? "TAVILY_API_KEY");
    public bool Enabled => cfg.GetValue<bool>("DryRun") || !string.IsNullOrWhiteSpace(Key);

    public async Task<List<Source>> QueryAsync(string query)
    {
        if (cfg.GetValue<bool>("DryRun"))
            return new() { new Source("DRY RUN sample source 1", "https://example.com/1", "Sample text."),
                           new Source("DRY RUN sample source 2", "https://example.com/2", "Sample text.") };
        if (!Enabled || string.IsNullOrWhiteSpace(query)) return new();
        try
        {
            var res = await http.PostAsJsonAsync("https://api.tavily.com/search",
                new { api_key = Key, query, search_depth = "basic", max_results = 5 });
            if (!res.IsSuccessStatusCode)
            {
                log.LogWarning("Search '{Query}' -> HTTP {Status}", query, (int)res.StatusCode);
                return new();
            }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var found = doc.RootElement.GetProperty("results").EnumerateArray()
                .Select(r => new Source(
                    r.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                    r.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                    r.TryGetProperty("content", out var c) ? c.GetString() ?? "" : ""))
                .Where(s => s.Url != "").ToList();
            log.LogInformation("Search '{Query}' -> {Count} results", query, found.Count);
            return found;
        }
        catch (Exception e) { log.LogError(e, "Search '{Query}' failed", query); return new(); }
    }
}
