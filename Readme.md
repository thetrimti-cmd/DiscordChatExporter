# DiscordChatExporter — Forum Archive Edition

[![Build](https://img.shields.io/github/actions/workflow/status/thetrimti-cmd/DiscordChatExporter/main.yml?branch=prime)](https://github.com/thetrimti-cmd/DiscordChatExporter/actions)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](License.txt)

> This edition extends [arandomhooman/DiscordChatExporter](https://github.com/arandomhooman/DiscordChatExporter),
> a **fork** of [**Tyrrrz/DiscordChatExporter**](https://github.com/Tyrrrz/DiscordChatExporter)
> with extra features (see [Additions in this fork](#additions-in-this-fork)). All credit for the original
> application goes to [Oleksii Holub (Tyrrrz)](https://github.com/Tyrrrz) and its contributors.
> Licensed under MIT, the same as upstream.

<p align="center">
    <img src="favicon.png" alt="Icon" />
</p>

**DiscordChatExporter** can export message history from any [Discord](https://discord.com) channel to a file.
It works with direct messages, group messages, and server channels, and supports Discord's dialect of
markdown as well as most other rich media features.

> [!WARNING]
> While **DiscordChatExporter** allows it, automating user accounts is against Discord TOS and may result in
> you getting banned. If possible, use a bot to export chat logs from accessible channels.

## Additions in this fork

On top of upstream **DiscordChatExporter**, this fork adds:

- **Continue / resume exports** — re-open an existing export and fetch only the messages added since,
  merging them into the existing file in place. Works for **JSON, HTML, CSV, and SQLite**, and can
  **continue an entire server in one click** (select-all across channels).
- **SQLite (`.db`) export format** — export a channel directly to a queryable SQLite database with
  built-in full-text search. Available in both the GUI and the CLI (`-f Db`).
- **Library with full-text search** — catalog your past exports and search message content across all of
  them at once (powered by the SQLite format).
- **Offline format conversion** — convert an existing **JSON** export into **HTML (dark/light), TXT, CSV,
  or SQLite** without re-downloading anything. Conversions stay high-fidelity: roles, colors, members,
  channels, and custom emoji are preserved via data embedded in the JSON export.
- **Count-backed progress & ETA** — progress and time-remaining estimates based on actual message counts
  rather than timestamp guesses.

## Forum Archive Edition

[Windows setup, changes, tests and limits](FORUM-ARCHIVE.md)

Designed for guide, build, patch-note and discussion archives:

- **Forum posts, not empty containers:** select one or more forums, then choose **Export entire forum**. Opening a server loads channels only. **Browse posts** loads posts for the selected channels on demand. **Include archived** defaults to on for fresh installs. CLI exports of a forum ID likewise discover both unless active-only discovery is selected. Media channels are treated like forums.
- **Faster JSON:** reaction counts remain available, but downloading every individual reactor is disabled by default. Turn on **Individual reaction users (JSON)** in advanced settings or use `--reaction-users` if that detail is needed. No Discord rate limits are bypassed.
- **Post metadata:** JSON retains the parent channel type, archived status, and known forum starter ID, post owner and applied tag IDs and names. The original post and all accessible replies are exported separately per thread.
- **Offline knowledge archive:** `tools/forum_archive.py` turns all downloaded JSON partitions into a per-post Markdown library, index and JSONL for AI analysis. It never connects to Discord and optionally copies local media. Windows builds bundle the standalone **ForumArchive.exe**. The script requires Python 3.9+.
- **Security/maintenance:** token persistence and automatic updates default to opt-in for fresh settings; updater targets this edition. Patched SQLite and refreshed compatible dependencies on .NET 10.

### Recommended workflow (Windows)

1. Use an authorized bot with read access and message-content permission. Never share a Discord token or upload it with exports.
2. Select one or more forums, check **Include archived**, and choose **Export entire forum**.
3. Choose **Export for AI analysis** to prepare **JSON** with no date range or message filter, oldest first, and enable **Download assets** plus **Reuse assets**. Leave individual reaction users off. Respect all rate limits; start with parallelism 1–2.
4. Keep the JSON and media folders as the master archive. Resume/continue when you need new replies; this app does not guarantee retrospective edits or deletions are synchronized.
5. Open **ForumArchive.exe** and choose the JSON folder and a separate output folder. Alternatively, run the script in PowerShell.

```powershell
py -3 tools/forum_archive.py "D:\DiscordExports" "D:\ForumLibrary" --copy-media
```

The output includes `index.md`, `index.json`, `messages.jsonl`, Markdown and HTML per thread, `index.html`, `messages.csv`, `archive.sqlite` and optional local media. A missing original post is flagged rather than silently represented as complete. Remote assets are linked, not fetched by this offline helper. Keep exports private and share only content you have permission to share.

CLI example (using the DISCORD_TOKEN environment variable containing your authorized bot token):

```powershell
.\DiscordChatExporter.Cli.exe export -c FORUM_CHANNEL_ID -f Json -o "D:\DiscordExports\" --include-threads All --media --reuse-media --parallel 2
```

## Download

This fork publishes its own builds on its [**Releases**](https://github.com/thetrimti-cmd/DiscordChatExporter/releases) page:

- **GUI** (desktop app): look for `DiscordChatExporter.*.zip`
- **CLI** (terminal app): look for `DiscordChatExporter.Cli.*.zip`

Or [build it from source](#building-from-source).

> [!IMPORTANT]
> To launch the GUI on macOS you may need to remove the download from quarantine:
> `xattr -rd com.apple.quarantine DiscordChatExporter.app`.

> [!NOTE]
> Community packages (Scoop, WinGet, AUR, Nix, Docker) track the **upstream** release, not this fork.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
git clone https://github.com/thetrimti-cmd/DiscordChatExporter.git
cd DiscordChatExporter

# Run the GUI
dotnet run --project DiscordChatExporter.Gui -c Release

# Run the CLI
dotnet run --project DiscordChatExporter.Cli -c Release -- --help

# Or produce a self-contained build (e.g. Windows x64)
dotnet publish DiscordChatExporter.Gui -c Release -r win-x64 --self-contained -o ./publish
```

## Features

- Cross-platform graphical and command-line interfaces
- Authentication via either a user or a bot token
- Multiple output formats: HTML (dark/light), TXT, CSV, JSON, **SQLite**
- Support for markdown, attachments, embeds, emoji, and other rich media features
- File partitioning, date ranges, message filtering, and other export options
- Self-contained exports that can be viewed offline
- **Resume/continue exports, a searchable export library, and offline conversion of JSON exports into any
  other format** (this fork)

## Screenshots

![channel list](.assets/list.png)
![rendered output](.assets/output.png)

## Credits

A fork of [**Tyrrrz/DiscordChatExporter**](https://github.com/Tyrrrz/DiscordChatExporter) by
[Oleksii Holub](https://github.com/Tyrrrz) and
[contributors](https://github.com/Tyrrrz/DiscordChatExporter/graphs/contributors), used under the MIT
license (see [License.txt](License.txt)). Please consider supporting the original author:
<https://tyrrrz.me/donate>.

## See also

- [**Chat Analytics**](https://github.com/mlomb/chat-analytics) — analyze chat patterns using DiscordChatExporter exports.
- [**DiscordChatExporter-frontend**](https://github.com/slatinsky/DiscordChatExporter-frontend) — a convenient viewer for exports.
