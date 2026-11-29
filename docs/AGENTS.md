# KuwentoLex

ASP.NET Core minimal API (C#) that generates bilingual (English/Tagalog) lessons with LLM and search APIs.
Source: `Program.cs`, `Pipeline.cs`, `Services.cs`, `wwwroot/index.html`. Data: `data/` (never delete saved lessons).

## Agent skills

### Issue tracker

Issues and specs live as local markdown files under `.scratch/<feature>/`. See `docs/agents/issue-tracker.md`.

### Triage labels

Default five-role vocabulary (`needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`). See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `CONTEXT.md` and `docs/adr/` at the repo root. See `docs/agents/domain.md`.
