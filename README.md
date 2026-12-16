# Rhodes.Core

Rhodes.Core is the runtime behind Closure, a local-first AI assistant that lives in the RhodesIsland workspace. It is a .NET 9 ASP.NET Core app that runs and talks to a local model server (llama.cpp, RustingStrata or PolyStrata), manages chats, memory, documents and a knowledge library, lets Closure work in a sandboxed workspace, and puts an approval gate in front of anything risky.

It isn't a standalone app. It's the core of a larger local setup: the RhodesIsland folder around it holds `Data`, `Models`, `Knowledge`, the model servers and the Linux shell scripts that set up and start everything. A second agent, Closure B, runs on haven (the home server) when its engine is up.

## What it does

- Chat with a local model through an OpenAI-compatible API, with streaming, thinking levels, compaction and automatic titles.
- Run the model server itself: pick the engine (llama.cpp, RustingStrata, PolyStrata), start and stop it, switch models, reserve the GPU for something else.
- Keep long-term memory in SQLite: inject relevant memories, extract new facts in the background, propose cleanups, and let Closure edit memories (with undo).
- Search a knowledge library (RimWorld sources, repos, .NET docs, lore, anything dropped in `Knowledge/`) and stored documents, PDFs and archives included.
- Work in a workspace: read, write and edit files, run commands, clone repos, decompile .NET DLLs, run Python in a sandbox, and send files back.
- See: view images and screenshots, and read videos as stills plus an optional transcript.
- Learn skills: a background review proposes reusable skills from past work, which Shapto verifies and accepts.
- Wake up on triggers (haven's disks and containers, logs, git pushes, pages, scripts, schedules) instead of a timer.
- Hand work to Closure B on haven: background jobs, `/goal` loops with a check command, and team jobs where A and B work as equals.
- Serve as a "custom model" for Rider, Visual Studio and VS Code through `/v1`.
- Web UI for chat, the home dashboard, Closure B, skills, triggers, files and a scratch chat.

## Chat

- Streaming chat (SSE) with stop, regenerate, pinning, title overrides and uploads (text, documents, images, video).
- **Thinking levels**: Off, Light, Full and Code, or Auto, which picks a level with cheap checks (no model call). Each level maps to a `reasoning_effort` word for models that support effort levels; Off turns thinking off.
- **Thinking safety**: a streaming filter splits `<think>` text into the reasoning box (stray closing tags included), and a repetition detector stops thinking that loops word for word.
- **Reasoning replay** (`Chat:KeepReasoning`): earlier reasoning goes back to the model via `preserve_thinking`. Closure keeps the "why" behind earlier tool calls and llama-server's cache stays warm, at the cost of filling the context sooner.
- **Compaction**: long chats are summarized before they overflow. The todo list survives compaction word for word.
- **Review modes**: after an answer, Little Handy can run a code review, a fact check and an answer check. Off, On, or Auto (only when the risk is real).
- **Auto-approve** (per chat): tools run without approval cards, for overnight work. Jobs and goals started from that chat inherit it.
- **TALK TO switch**: a chat can talk to Closure (A, laptop) or Closure B (haven).
- `ask_shapto` shows a question card with preset options and a free-text box instead of guessing.
- **Versions**: any of Shapto's messages can be edited in place, and regenerating keeps the old reply. Each keeps its old version, switched with ◀ 2/3 ▶ under the message (`forks_json` per chat, see `ConversationBranching`). Only the shown version goes to the model; versions inside the compacted part are dropped.
- **Chat page**: COPY on every reply (as Markdown), RETRY on a failed message, maths with KaTeX (`$…$`, `$$…$$`, `\(…\)`, `\[…\]`), Mermaid diagrams from ```` ```mermaid ```` blocks (loaded on first use), unsent text and scroll position kept per chat (browser storage), and ⤓ in the chat list to download a chat as Markdown (`GET /chats/{id}/export`).

## Engines and models

- Engines come from `Data/engines.ini`: **llama.cpp** (llama-server, router mode with `models.ini`), **RustingStrata** (its own models file and calibration) and **PolyStrata** (serves the one model its run script was set up with; model name, sampling and vision live in the engine's section).
- Only one engine runs on the laptop at a time. A server that was already running (from `Start-Rhodes.sh`) is adopted, not restarted.
- On llama.cpp, switching models goes through router mode (`--models-preset models.ini`, `--models-max 1`). A switch applies from the next message.
- **RESERVE / RELEASE** keeps Rhodes off the laptop engine while another program uses it (e.g. a game calling PolyStrata).
- Choices are saved in `Data/appsettings.Local.json` (`Engine:Current`, `Engine:StrataModel`, `LmStudio:Model`).
- Closure B's engine is the `[helper]` section of `engines.ini` (url, model, context, enabled), with a cached `/health` check.

## Memory

- SQLite memory store (`memory.db`) with ranking by relevance, recency and use. Relevant memories are injected into each turn.
- **Background memory pass**: once Shapto has been quiet for a few minutes, new messages of recent chats go through the extractor, one chat per check. The chat cache is warmed up again afterwards.
- **Memory edits**: `update_memory` and `forget_memory` work only on memories `search_memory` showed in the same turn. Every change is logged and has an UNDO button on the chat page.
- **Cleanup proposals** (memory review on the home page): merge, archive, retype and delete suggestions. Nothing changes until Shapto accepts.
- Daily backups while Rhodes runs, plus one on every start (`Memory:BackupCopiesToKeep`).

## Knowledge library and documents

- `knowledge.db` stays in step with the `Knowledge/` folder: new and changed files are indexed, deleted ones are forgotten. Every text file counts (code, configs, docs, logs, .docx, .html); binaries are skipped.
- The first subfolder is the collection (`Knowledge/RimWorld/…` → "RimWorld"). Committed NuGet folders only contribute their API docs, once per package.
- Reindexing runs at start, every minute, and on `POST /knowledge/reindex` (`Fill-Knowledge.sh` calls it). Repo copies in `Knowledge/Repos` are pulled when the core starts.
- Documents (uploads, web pages, GitHub files) are stored with line maps for long files. PDFs are read with PdfPig, .7z and .rar archives with SharpCompress.

## Skills

- Skills are reusable how-tos with optional `references/`, `templates/` and `scripts/` files. Closure reads them with `skill_view`.
- **Background skill review**: after a stretch of real work (several tool calls, or a correction), Closure asks herself whether a skill should be written or improved. Proposals wait on the Skills page.
- **VERIFY** has a fresh model call check a proposal against the chat it came from (claims, risks, scope, overlap). Rhodes checks that the paths it names exist. **FIX FROM CHECK** rewrites the proposal from the findings.
- A chat starting stops any review, so it never holds up a conversation.

## Workspace and tools

Tools the model can use (writes, commands and web access go through approvals unless auto-approve is on):

| Area | Tools |
| --- | --- |
| Memory | `search_memory`, `save_memory`, `update_memory`, `forget_memory` |
| Past chats | `search_chats`, `read_chat` |
| Knowledge and documents | `search_knowledge`, `read_knowledge`, `search_document`, `read_document` |
| Web | `web_search`, `web_fetch`, `clone_repo` |
| Workspace files | `list_files`, `read_file`, `write_file`, `edit_file`, `delete_file`, `create_zip`, `send_files` |
| Commands and code | `run_command`, `run_python`, `decompile` |
| Media | `view_image`, `read_video` |
| Artifacts | `create_artifact`, `edit_artifact`, `read_artifact` |
| haven | `haven_status`, `haven_containers`, `haven_run_command`, `haven_copy_file` |
| Planning and people | `todo_list`, `ask_shapto` |
| Skills | `skill_view`, `skill_manage` |
| Triggers and journal | `manage_triggers`, `leave_card`, `write_journal` |
| Helpers and jobs | `little_handy`, `dispatch_job`, `check_job`, `list_jobs`, `cancel_job`, `start_goal`, `start_team_job` |
| Closure B only | `ask_helper`, `write_notes`, `post_to_channel`, `read_channel` |

Safety details:

- **Syntax check after every write/edit**: XML and JSON are parsed in-process; Python, shell and JavaScript go to `python3`, `bash -n` and `node --check` when installed.
- **Stale-overwrite guard**: `write_file` refuses to replace a file nobody has read, or one that changed since (e.g. edited in Rider).
- **Folder notes**: an `AGENTS.md` (or `CLAUDE.md`) in a workspace folder or above it is shown the first time a tool touches that folder, so per-project rules (naming schemes, sound setup, build steps) arrive when they matter, without touching the system prompt.
- `decompile` uses `ilspycmd` (`dotnet tool install --global ilspycmd`). Listing and reading types need no approval; exporting a project does.
- `view_image` converts images with ffmpeg and can crop to zoom in. `read_video` takes stills with ffprobe/ffmpeg and transcribes when `Media:TranscribeCommand` is set.
- haven is reached over SSH with the key this computer already has (`Haven:Host`, `Haven:User`, `Haven:Port`, `Haven:DockerCommand`). A haven that's off is reported as off; nothing ever wakes it.
- `run_python` runs in a sandbox: on Linux, `Data/python/python` is a wrapper from `Setup-Rhodes.sh` that runs Python with no network.
- **Artifacts** are self-contained HTML pages or SVG pictures she makes for Shapto, kept with every version in `Data/artifacts/{id}/`. They open from a card in the chat (preview, code, version picker, open in a tab, download). Pages always run sandboxed (an iframe `sandbox` plus a CSP `sandbox` header, never same-origin), and the access gate refuses requests marked `Origin: null` or `Sec-Fetch-Site: cross-site` (except plain page loads), so an artifact can't call Rhodes even from localhost. HTML files opened from the Files page get the same CSP sandbox.

## Approvals and access

- Approval cards for writes, commands, web requests and other risky actions, with allow-once and always-allow rules.
- Work without a chat stream (Closure B's jobs, trigger wakes) asks through `GET /approvals/pending`. The chat page and ShapBot poll it and show the usual buttons. Agents never approve each other.
- The web app and `/v1` are behind an access token (`Security:AccessToken`, or generated once into `Data/access-token.txt`), with a login page. Localhost can be let through with `Security:AllowLocalhost`.

## Triggers

- The timed heartbeat is gone. Triggers are plain-code checks on an interval (and right after the laptop wakes), set up on the Triggers page.
- Built-in kinds: haven metric, haven container, log watch, git remote, http and schedule, plus script triggers from `Data/triggers` (`.sh` runs with bash, `.py` with python3), so new checks need no rebuild.
- A fired trigger leaves a card, logs it, or wakes Closure with the finding and its own prompt.
- With haven's engine up, wakes and Little Handy run there (Closure B) in parallel with chats on the laptop (Closure A). With it down, everything falls back to the laptop, where wakes wait for quiet and stop for chats.

## Closure B: jobs, /goal and team jobs

- Closure B is Little Handy grown up: a stateless worker whose whole character is `Data/closure-b.md` (optional first line `name: …`), read fresh for every job and editable on the CLOSURE B page without a rebuild.
- `little_handy` is the blocking helper inside Closure A's turn. `dispatch_job` gives B background work and returns at once; his report reaches A in her next turn as a "finished jobs" block.
- Each job keeps a notes file (`Data/jobs/{id}.md`), so a job stopped by a chat or a crash carries on from its notes. B may delegate one level deep (`ask_helper`), for context isolation only.
- `/goal`: A sets it up with `start_goal` (workspace folder, a check command, a round and time budget). Shapto approves it once, and B works in rounds until the check exits 0, the budget runs out, or progress stops.
- Team jobs (`start_team_job`): A and B work as equals in rounds, splitting the work through claims in a shared channel (`Data/jobs/{id}-channel.md`; a claimed file can't be written by the other). Code changes go on their own branch, and Rhodes's check keeps or rolls back each round.
- Finished jobs leave a notice on the chat page that stays until dismissed.

## IDE endpoint (`/v1`)

`GET /v1/models` and `POST /v1/chat/completions` let Rider, Visual Studio and VS Code use Closure as a custom model. The IDE's "API key" is the Rhodes access token.

- `closure` runs a full Closure turn (persona, memory, knowledge library, tools, Little Handy) in a real Rhodes chat. An IDE chat is matched to its Rhodes chat by its first message, and only the newest message is sent.
- `closure-direct` passes the request straight to the loaded model, for autocomplete, commit messages and titles.
- The IDE's own system prompt and tools are ignored. With `Ide:SkipApprovals` (on by default), her tools run without approval cards in IDE turns.

## Web UI

| Page | What it's for |
| --- | --- |
| Home (`home.html`) | Status, ENGINE / MODEL / SETTINGS panels, system panel (CPU, RAM, VRAM, GPU, disk, battery, sleep / restart / shut down), memory with cleanup proposals, journal, tests, and a workbench for the core's inspection endpoints |
| Closure (`chat.html`) | Chats, thinking level, auto-approve, TALK TO, question cards, approval cards from background work, file download cards |
| Closure B (`agents.html`) | B's persona, jobs, goals and team channels |
| Skills (`skills.html`) | Skills and proposals: accept, VERIFY, FIX FROM CHECK, REVIEW NOW |
| Triggers (`triggers.html`) | Triggers, their runs, and script triggers |
| Files (`files.html`) | Browse, preview, upload, download (folders as zip), rename and delete inside allowed roots |
| Scratch (`scratch.html`) | A throwaway LM Studio–style chat for roleplay or other personas |

Settings on the home page are saved to `Data/appsettings.Local.json`. Live settings apply at once; the rest show RESTART PENDING. Secrets (the access token, API keys) and the database path stay hand-edited.

### Scratch chat

No memory, no tools, nothing saved on the core: the history lives in the browser tab. Personas (name, system prompt, temperature, thinking) are saved in `Data/scratch-personas.json`.

### Power buttons and polkit

Started from a terminal in the desktop session, `systemctl suspend|reboot|poweroff` is already allowed. When the core runs as a service (outside the session), polkit refuses it and the SYSTEM panel shows the error. Allow just those actions for the user the core runs as with `/etc/polkit-1/rules.d/50-rhodes-power.rules`:

```js
polkit.addRule(function (action, subject) {
    var powerActions = [
        "org.freedesktop.login1.suspend",
        "org.freedesktop.login1.reboot",
        "org.freedesktop.login1.power-off",
        "org.freedesktop.login1.suspend-multiple-sessions",
        "org.freedesktop.login1.reboot-multiple-sessions",
        "org.freedesktop.login1.power-off-multiple-sessions"
    ];
    if (subject.user == "sinclair" && powerActions.indexOf(action.id) >= 0) {
        return polkit.Result.YES;
    }
});
```

### File roots

By default the Files page shows the RhodesIsland folder, Closure's workspace and the knowledge library (read-only). To choose your own, set `Files:Roots` in `Data/appsettings.Local.json` (this replaces the defaults):

```json
"Files": {
  "Roots": [
    { "Name": "RhodesIsland", "Path": "/home/sinclair/RhodesIsland" },
    { "Name": "Models", "Path": "/home/sinclair/models", "ReadOnly": true }
  ]
}
```

Paths from the browser can't leave their root: `../` and links pointing outside are refused. Delete moves things to `.rhodes-trash` inside the same root.

## Project structure

- `Agents/` — Closure B: persona file, shared worker loop, jobs, goals, team channel, and A's job tools
- `Approvals/` — approval requests, rules and the pending list
- `Chat/` — chat loop, conversations, compaction, titles, thinking levels and filters, reasoning replay, review modes, model manager, and the `/v1` endpoints
- `Documents/` — document store, document maps and text extraction (PDF, archives, Office, HTML)
- `Engines/` — `engines.ini` catalog, the engine manager, and Closure B's helper engine
- `Files/` — the Files page: roots, path checks and endpoints
- `Heartbeat/` — wake runner, activity tracking, journal and brief cards
- `Knowledge/` — knowledge library database, chunker and indexer
- `Media/` — video reading (ffprobe/ffmpeg) and optional transcription
- `Memory/` — memory store, ranking, extraction, background pass, cleanup review and backups
- `Sandbox/` — sandboxed Python
- `Scratch/` — scratch chat endpoints and personas
- `Security/` — access gate and login
- `Settings/` — home-page settings and the local settings file
- `Skills/` — skill store, background review and verifier
- `SystemControl/` — the laptop's vitals and power buttons
- `Testing/` — behavior test runner
- `Tools/` — tool implementations (see the table above)
- `Triggers/` — trigger store, check kinds, and the service that hands wakes to Closure A or B
- `Web/` — web fetching and GitHub page extraction
- `Workspace/` — workspace folder, process runner, diffs, syntax check and the read ledger
- `wwwroot/` — the web UI (HTML, CSS, JS; marked, DOMPurify and highlight.js in `lib/`)
- `Program.cs` — service wiring, routes, hosted services and startup

## Stack

- C# / .NET 9, ASP.NET Core Minimal APIs
- SQLite via `Microsoft.Data.Sqlite` (memory, knowledge, documents)
- PdfPig (PDFs) and SharpCompress (.7z / .rar)
- llama.cpp, RustingStrata or PolyStrata as the model server, spoken to over an OpenAI-compatible API
- Plain HTML / CSS / JavaScript UI

## Requirements

- .NET 9 SDK
- Linux (Fedora on the laptop). Power buttons, the Python sandbox wrapper and the scripts assume Linux; the core itself builds anywhere .NET 9 does.
- A model server set up in `Data/engines.ini`
- Optional: `ffmpeg` / `ffprobe` (images and video), `ilspycmd` (decompiling), `python3`, `node` (syntax checks), an SSH key for haven, a GitHub token for better rate limits

## Getting started

Inside the full RhodesIsland setup, use the shell scripts at its root: `Setup-Rhodes.sh` once (it also creates the Python sandbox wrapper), then `Start-Rhodes.sh`, which starts the model server and the core. `Fill-Knowledge.sh` fills the knowledge library and asks the core to reindex.

To build and run the core on its own:

```bash
dotnet restore
dotnet build
dotnet run --project Rhodes.Core.csproj
```

The core logs the URL it listens on. Log in with the access token.

## Configuration

Read in this order:

- `appsettings.json`
- `appsettings.Development.json`
- `Data/appsettings.Local.json` (optional; where the home page saves its settings, so they survive updates)
- `Data/engines.ini` and the engine's `models.ini` / models file

Common settings: model URL and model (`LmStudio:*`, the section name is historical), engine choice (`Engine:*`), memory database and backups (`Memory:*`), haven (`Haven:*`), IDE behavior (`Ide:SkipApprovals`), reasoning replay (`Chat:KeepReasoning`), file roots (`Files:Roots`), video transcription (`Media:TranscribeCommand`), and the access token.

Files Closure and Shapto edit by hand, all in `Data/`: `persona.md` (Closure A), `closure-b.md` (Closure B), `code-style.md`, `scratch-personas.json`, and scripts in `triggers/`.

## Operational notes

- Risky actions go through approvals unless a chat has auto-approve on or the turn comes from an IDE.
- Model health is checked before a chat turn or a wake.
- Memory extraction, skill review and memory cleanup run in the background only while Shapto is quiet, and stop as soon as a chat starts.
- Nothing in Rhodes wakes haven.

## License

This project is distributed under the terms of the included `LICENSE.txt` file.
