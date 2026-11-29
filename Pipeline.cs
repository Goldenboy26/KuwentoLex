using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KuwentoLex;

public class Pipeline(Llm llm, Search search, Store store, IConfiguration cfg)
{
    private const string Persona = """
You are KuwentoLex, a patient teacher for a Filipino learner who is a programmer (C#, ASP.NET Core, SQL Server, EF Core).
Teach in simple English mixed with natural Tagalog. Accuracy comes before storytelling.
When you use an analogy, say where it stops being accurate. Keep technical terms in English.
Never invent sources, URLs, quotes, or test results. Never claim code was executed.
""";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task RunAsync(Job job)
    {
        try
        {
            var prior = store.All().Where(l => l.Topic.Equals(job.Topic, StringComparison.OrdinalIgnoreCase))
                                   .OrderBy(l => l.Day).ToList();
            job.Day = prior.Count + 1;
            var history = prior.Count == 0 ? "none" : string.Join("; ", prior.Select(l => $"Day {l.Day}: {l.Title}"));

            string title = job.Topic, objective = "", concepts = "";
            var queries = new List<string>();
            var sources = new List<Source>();
            var evidence = new List<Evidence>();
            string claimsJson = "[]", researchBy = "";

            // A. Understand
            await Step(job, 0, async () =>
            {
                var (t, p) = await llm.AskAsync("Default", Persona,
                    $"Topic: {job.Topic}\nThis is Day {job.Day}. Earlier lessons: {history}.\n" +
                    "Plan ONLY this day's lesson (small, builds on earlier ones). Reply with JSON only: " +
                    "{\"title\":\"\",\"objective\":\"\",\"concepts\":[\"max 4\"],\"queries\":[\"2-3 web search queries\"]}");
                using var doc = JsonDocument.Parse(Cut(t, '{', '}'));
                title = Str(doc.RootElement, "title") is { Length: > 0 } tt ? tt : job.Topic;
                objective = Str(doc.RootElement, "objective");
                concepts = string.Join(", ", Strs(doc.RootElement, "concepts"));
                queries = Strs(doc.RootElement, "queries");
                if (queries.Count == 0) queries.Add(job.Topic);
                return $"via {p}";
            });

            // B. Research
            await Step(job, 1, async () =>
            {
                foreach (var q in queries.Take(3))
                    foreach (var s in await search.QueryAsync(q))
                        if (sources.All(x => x.Url != s.Url)) sources.Add(s);
                sources = sources.Take(8).ToList();
                if (sources.Count == 0)
                    return search.Enabled ? "Walang nahanap na source." : "Walang TAVILY_API_KEY: ang lesson ay UNVERIFIED.";
                var (t, p) = await llm.AskAsync("Default", Persona,
                    $"Topic: {job.Topic}\nConcepts: {concepts}\nSources:\n{Numbered(sources)}\n" +
                    "Extract up to 8 key factual claims useful for this lesson, using ONLY these sources. " +
                    "JSON array only: [{\"claim\":\"\",\"sources\":[1]}]");
                claimsJson = t; researchBy = p;
                return $"{sources.Count} sources, via {p}";
            });

            // C. Independent verification (uses a different provider than Research when possible)
            await Step(job, 2, async () =>
            {
                if (sources.Count == 0) return "Skipped (walang sources)";
                var (t, p) = await llm.AskAsync("Verify", Persona,
                    "You are an independent fact-checker. Do not trust the claims automatically.\n" +
                    $"Sources:\n{Numbered(sources)}\n\nClaims:\n{claimsJson}\n\n" +
                    "Classify each claim using ONLY the source text: CONFIRMED (2+ independent sources agree), " +
                    "SUPPORTED (one reliable source), DISPUTED, VERSION-DEPENDENT, OUTDATED, or UNVERIFIED. " +
                    "JSON array only: [{\"claim\":\"\",\"status\":\"\",\"sources\":[1],\"why\":\"\"}]",
                    avoid: researchBy);
                try { evidence = JsonSerializer.Deserialize<List<Evidence>>(Cut(t, '[', ']'), JsonOpts) ?? new(); }
                catch (Exception) { return $"Via {p}: hindi mabasa ang sagot, kaya UNVERIFIED lahat."; }
                return $"{evidence.Count} claims, via {p}";
            });

            var ctx = $"Topic: {job.Topic}\nDay {job.Day}: {title}\nObjective: {objective}\nConcepts: {concepts}\n" +
                      $"Earlier lessons: {history}\n" +
                      (evidence.Count == 0
                          ? "Evidence: NONE. No web verification was possible. Say plainly that this lesson is from general knowledge and UNVERIFIED.\n"
                          : "Evidence (teach CONFIRMED/SUPPORTED/VERSION-DEPENDENT/DISPUTED as facts; label anything else as unverified): "
                            + JsonSerializer.Serialize(evidence, JsonOpts) + "\n");

            var sec = new Dictionary<int, string>();

            // D+E. Lesson design and story
            await Step(job, 3, async () =>
            {
                var (t, p) = await llm.AskAsync("Default", Persona, ctx +
                    "\nWrite ONLY these sections, each starting with the exact heading line:\n" +
                    "### 1. Today's Mission\n### 2. The Story (relatable characters, a real problem, some dialogue; simple English with Tagalog explanations)\n" +
                    "### 3. What Actually Happened? (separate the story analogy from the real explanation)\n" +
                    "### 4. Concept Breakdown (small steps)\n" +
                    "### 6. Real-World Example (for programming: C# code, expected output, notes on key lines)\n" +
                    "### 8. Common Mistakes\n### 13. Next Episode (short preview)");
                foreach (var kv in Sections(t)) sec[kv.Key] = kv.Value;
                return $"via {p}";
            });

            // F+G. Dictionary coach and visual designer
            await Step(job, 4, async () =>
            {
                var (t, p) = await llm.AskAsync("Default", Persona, ctx +
                    "\nWrite ONLY these sections, each starting with the exact heading line:\n" +
                    "### 5. Visual Explanation (one Mermaid flowchart in a ```mermaid block; labels in [square brackets] with plain letters and numbers only, no quotes or parentheses; then 1-2 explanatory lines)\n" +
                    "### 7. English–Tagalog Dictionary (5-8 words. For each: Simple English, Tagalog, English example, Tagalog explanation, meaning in this topic. Keep technical terms in English.)");
                foreach (var kv in Sections(t)) sec[kv.Key] = kv.Value;
                return $"via {p}";
            });

            // H. Learning evaluator
            await Step(job, 5, async () =>
            {
                var (t, p) = await llm.AskAsync("Default", Persona, ctx +
                    "\nWrite ONLY these sections, each starting with the exact heading line:\n" +
                    "### 9. Knowledge Check (exactly 3 questions: recall, understanding, application. Do NOT give answers.)\n" +
                    "### 10. Today's Challenge (one small exercise. Hints only, no full solution.)");
                foreach (var kv in Sections(t)) sec[kv.Key] = kv.Value;
                return $"via {p}";
            });

            // Assemble. Sections 11 and 12 are built by code from real data, never by the model.
            await Step(job, 6, () =>
            {
                sec[11] = BuildNotes(evidence, sources.Count > 0, search.Enabled);
                sec[12] = BuildRefs(evidence, sources);
                var md = new StringBuilder($"# DAY {job.Day} — {title}\n\n");
                if (cfg.GetValue<bool>("DryRun"))
                    md.AppendLine("> **DRY RUN** — sample content only. No AI or web search was called.\n");
                for (var n = 1; n <= 13; n++)
                    md.AppendLine((sec.TryGetValue(n, out var body) ? body : $"### {n}.\n(Kulang ang section na ito. Subukan ulit.)") + "\n");
                var lesson = new Lesson(job.Id, job.Topic, job.Day, title, md.ToString(), DateTime.UtcNow);
                store.Add(lesson);
                job.Result = lesson;
                return Task.FromResult("Saved");
            });

            job.Status = "done";
        }
        catch (Exception e)
        {
            job.Status = "failed";
            job.Error = e.Message;
        }
    }

    private static async Task Step(Job job, int i, Func<Task<string>> work)
    {
        var ph = job.Phases[i];
        ph.Status = "running";
        try { ph.Note = await work(); ph.Status = "done"; }
        catch (Exception e) { ph.Status = "failed"; ph.Note = e.Message; throw; }
    }

    private static string Cut(string s, char open, char close)
    {
        var a = s.IndexOf(open); var b = s.LastIndexOf(close);
        if (a < 0 || b < a) throw new InvalidOperationException("Hindi JSON ang sagot ng model.");
        return s[a..(b + 1)];
    }

    private static string Str(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static List<string> Strs(JsonElement e, string n) =>
        e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").ToList()
            : new();

    private static string Numbered(List<Source> src) =>
        string.Join("\n\n", src.Select((s, i) => $"[{i + 1}] {s.Title} ({s.Url})\n{s.Snippet}"));

    // Split model output into sections keyed by their number ("### 5. ..." -> 5)
    private static Dictionary<int, string> Sections(string md)
    {
        var d = new Dictionary<int, string>();
        var cur = 0; var sb = new StringBuilder();
        void Flush() { if (cur > 0) d[cur] = sb.ToString().Trim(); sb.Clear(); }
        foreach (var line in md.Split('\n'))
        {
            var m = Regex.Match(line, @"^#{2,3}\s*(\d+)\.");
            if (m.Success) { Flush(); cur = int.Parse(m.Groups[1].Value); sb.AppendLine(line.TrimEnd()); }
            else if (cur > 0) sb.AppendLine(line.TrimEnd());
        }
        Flush();
        return d;
    }

    private static string Cell(string s) => s.Replace("|", "/").Replace("\n", " ");

    private static string BuildNotes(List<Evidence> ev, bool hadSources, bool searchOn)
    {
        const string head = "### 11. Research and Verification Notes\n";
        const string tail = "\n\nAng mga code example sa lesson na ito ay hindi pinatakbo ng app. Subukan mo ang mga ito sa sarili mong machine.";
        if (!searchOn)
            return head + "**UNVERIFIED** — Walang search key (TAVILY_API_KEY), kaya walang na-check online. Galing ang lesson na ito sa general knowledge ng AI model." + tail;
        if (!hadSources || ev.Count == 0)
            return head + "**UNVERIFIED** — Walang nakuhang web source na magagamit sa pag-verify." + tail;
        var sb = new StringBuilder(head + "| Claim | Status | Why |\n|---|---|---|\n");
        foreach (var e in ev) sb.AppendLine($"| {Cell(e.Claim)} | **{Cell(e.Status)}** | {Cell(e.Why)} |");
        return sb + tail;
    }

    private static string BuildRefs(List<Evidence> ev, List<Source> src)
    {
        const string head = "### 12. References\n";
        var used = ev.SelectMany(e => e.Sources).Where(i => i >= 1 && i <= src.Count).Distinct().OrderBy(i => i).ToList();
        if (used.Count == 0) return head + "Walang web source na ginamit.";
        var sb = new StringBuilder(head);
        foreach (var i in used)
        {
            var s = src[i - 1];
            var supports = string.Join("; ", ev.Where(e => e.Sources.Contains(i)).Select(e => e.Claim.Length > 90 ? e.Claim[..90] + "…" : e.Claim));
            sb.AppendLine($"- [{s.Title.Replace("[", "(").Replace("]", ")")}]({s.Url}) — supports: {supports}");
        }
        return sb.ToString();
    }
}