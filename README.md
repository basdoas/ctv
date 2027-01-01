# ctv

.░░██████░░████████░░░██░░░░██░░░░░░░░.
.░██░░░░░░░░░░██░░░░░░██░░░░██░░░░░░░░.
.░██░░░░░░░░░░██░░░░░░██░░░░██░░░░░░░░.
.░██░░░░░░░░░░██░░░░░░░██░░██░░░░░░░░░.
.░░██████ool░░██erminal░████ibe░client.
.

A terminal chat client written in mostly C# with gradient themes and in-app configuration.

## Install

### Any Linux (x86_64)

```bash
curl -fsSL https://raw.githubusercontent.com/basdoas/ctv/main/install.sh | bash
```

Downloads the latest release, checks its SHA-256 and installs it to `~/.local/bin` (or `/usr/local/bin` when run as root).
Options: `--version 0.2.0`, `--prefix /usr/local`, `--from-source` (needs the .NET SDK and clang), `--uninstall` (add `--purge` to also delete `~/.config/ctv`).

### Fedora (dnf)

```bash
# Fedora 41+ (dnf5)
sudo dnf config-manager addrepo --from-repofile=https://basdoas.github.io/ctv/ctv.repo

# Fedora 40 and older (dnf4: sudo dnf install dnf-plugins-core first)
sudo dnf config-manager --add-repo https://basdoas.github.io/ctv/ctv.repo

sudo dnf install ctv
```

Updates arrive with `sudo dnf upgrade`.

### Releases (maintainers)

Push a tag such as `v0.1.0`. `.github/workflows/release.yml` builds the native binary, then publishes the tarball + `SHA256SUMS`, the RPM and the dnf repository.

### Updates

Prebuilt `ctv` binaries check GitHub for a new release once every 24 hours in the background, verify the SHA-256 checksum, and update themselves automatically (taking effect on the next start).

- Run `/update` to check and install immediately.
- Disable auto-update in `/settings` (`Auto-update`) or by setting `CTV_NO_AUTO_UPDATE=1`.
- Fedora `dnf` installs are updated via `sudo dnf upgrade` instead.

## Run

```bash
dotnet run                                  # JIT, fast iteration
dotnet publish -c Release -r linux-x64      # native AOT binary (needs clang + zlib1g-dev)
```

On first start ctv walks you through adding a provider. Everything can be changed later inside the app.

## Commands

| command | what it does |
|---|---|
| `/login` | add a new account or update an existing one (keeps multiple accounts) |
| `/accounts` | view, switch, add, or remove logged-in accounts (alias: `/provider`) |
| `/logout [id]` | clear stored API key for an account (or pick interactively) |
| `/auth` | show authentication status for all configured accounts |
| `/model [[acct:]name]` | browse models across **all** logged-in accounts together, or set one directly |
| `/theme` | pick a theme (`aurora`, `tokyo`, `dracula`, `nord`, `sunset`, `ocean`, `neon`, `mono`) |
| `/system` | edit the system prompt |
| `/config` | show config file, version, and providers |
| `/settings` | interactive settings menu (theme, agent step/tool-call limits, sampling, auto-approve, auto-update) |
| `/permissions` | view and manage safety allow-list, auto-approve, and trusted folders |
| `/trust` | manage trusted folders outside the working directory (`add`, `remove`, `clear`) |
| `/todos` | view and manage session todos (`add`, `done`, `undo`, `rm`, `clear`) |
| `/memories` | view and manage persistent memories (`add`, `rm`, `clear`) |
| `/mcp` | manage MCP tool servers (`add`, `toggle`, `remove`, `reload`) |
| `/skills` | list or remove installed Agent Skills (`SKILL.md`) |
| `/extensions` | list custom slash commands from `~/.config/ctv/extensions/` |
| `/marketplace` | browse and install MCP servers, commands, and skills |
| `/save <name>` / `/load <name>` | save or load named conversations (`/sessions`, `/delete-session`) |
| `/questions` | answer pending clarifying questions from the assistant |
| `/artifacts` | browse and copy code blocks from the last response |
| `/update` | check for a new ctv version and install it now |
| `/clear` | clear conversation & session permissions |
| `/quit` | exit (Ctrl+C stops a running answer) |

## File & Terminal Access (Agentic)

- **File Attachments**: Reference any file using `@path`, e.g.:
  ```
  @./src/Program.cs can you optimize this loop?
  ```
- **Shell Commands**: Execute local terminal commands with `!command`, optionally followed by two spaces and a question:
  ```
  !git status
  !dotnet test  explain the failing test
  ```
- **Native agent runtime**: OpenAI-compatible HTTP providers receive CTV's own structured tool schemas. Calls have stable IDs, execute in source order, return correlated results, and are bounded per response. Other providers retain the XML compatibility path; the native runtime does not require or wrap `agy`.
- **Workspace tools**: `list_dir`, `grep`, and `glob` provide read-only directory exploration in addition to file, shell, Git, todo, memory, and MCP tools.

## Safety & Permissions

Every file read and shell execution is protected by a safety gate:
1. **Allow once**: Run the action this one time.
2. **Allow in this session**: Trust the action until ctv exits or `/clear`.
3. **Always allow this action**: Persist this exact command or action to `~/.config/ctv/config.json`.
4. **Always allow everything (auto-mode)**: Auto-approve future actions, except operations that always require fresh approval.

File access is confined to the current working directory and explicitly trusted folders; symbolic links are resolved before the check. Read approvals are path-specific, so approving one file does not approve every file. The native runtime executes calls in response order, correlates each result with its call ID, and stops at the configured per-response call budget. Dangerous shell commands, mutating Git operations, MCP startup, plugin installation, and model-requested persistent memory writes require fresh approval even in auto-mode.

Use `/permissions` to inspect, edit, or reset your allow-list at any time.

## Providers & Multi-Account Support

Google Antigravity (`agy`), Google Gemini (both **Google OAuth via `gemini` CLI** and **AI Studio API Key**), OpenAI, Anthropic (Claude), NVIDIA NIM, Mistral, OpenRouter, Groq, Ollama, or any custom OpenAI-compatible endpoint.
API keys can be stored in `~/.config/ctv/config.json` (file mode 600) or referenced as `env:VAR_NAME`.

- **Multiple Simultaneous Accounts**: Run `/login` as many times as you like to add multiple accounts (even multiple accounts of the same provider, e.g. `personal` and `work`). For **Google Gemini CLI**, additional Google OAuth accounts automatically get isolated profiles under `~/.config/ctv/profiles/<id>`.
- **Unified `/model` Catalog**: Running `/model` queries all your logged-in accounts in parallel and shows every account's models in one searchable picker (`<model>  ·  <Account>`). Selecting any model switches to that account and model automatically.
- **Automatic Quota Failover**: If the active account hits an HTTP `429` / `RESOURCE_EXHAUSTED` / quota limit before streaming starts, `ctv` automatically fails over to your next compatible logged-in account.

### Google Antigravity (`agy`) & Regular Gemini Support
- **Google Antigravity (`agy`)**: Run `/login` → **Google Antigravity (agy)** to chat using your `agy login` session (shows your signed-in Google email and can launch `agy login` right from `ctv`).
- **Regular Google Gemini (OAuth & API Key)**: Run `/login` → **Google Gemini (Google OAuth / CLI)** (uses `@google/gemini-cli` with isolated multi-account OAuth profiles) or **Google Gemini (API Key)** (supports AI Studio keys, `GEMINI_API_KEY` / `GOOGLE_API_KEY`, and `ya29.`/`Bearer` OAuth tokens).
- **Workspace Rules & Skills**: `ctv` automatically discovers project `GEMINI.md`, `AGENTS.md`, `.agents/rules/*.md`, and `.agents/skills/*/SKILL.md` from your current directory up to the Git root.

Adding a provider = one class implementing `IChatProvider` in `Providers.cs`.
