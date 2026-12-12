# Forum Archive Edition 3.0.0-forum.2

## Windows x64 quick start

1. Extract the whole ZIP to a new folder and open **DiscordChatExporter.exe**. The app includes its .NET runtime. Use an authorized bot with channel access, Read Message History and Message Content enabled. Keep credentials private. The token field stays masked and saving it is optional.
2. Select a server and one or more forum or media channels. Leave **Include archived** checked for full coverage. Choose **Export entire forum** or **Browse posts**. In the post list, filter by title or tag before making your selection. Changing the filter clears the selection. **Back to channels** restores the parent selection.
3. For a game knowledge base, use **Export for AI analysis** in the export dialog. It selects chronological JSON, clears filters, dates and partition limits, and keeps reaction counts without requesting individual reactors. Enable **Download assets** if wanted. With **Reuse assets** and the default location, posts share a single Forum-assets folder. Start with two workers in Settings. Use a short dedicated destination such as `D:\Guides`.
4. Run **ForumArchive.exe** on the completed JSON folder. Choose a separate, dedicated output folder. Existing generated files with matching names will be replaced. The converter works offline and includes its own Python runtime. Keep the original JSON and media together.
5. Start with **messages.jsonl** for AI. Each row carries the original message, identity and reply metadata, thread title, parent, tags, starter status and Discord permalink. Use **index.md** or **index.html** to browse the conversation. **archive.sqlite** has posts and messages tables with text IDs and full JSON records. **messages.csv** is a flattened view. Import ID columns as text to avoid rounding. The app also exports rich HTML, CSV and searchable SQLite directly.

## Resume and update

- Stop cancels loading, discovery, export and quota waits. To resume, repeat the same export to the same destination with the same options. Choose Skip when prompted to keep verified completed files. Interrupted posts are fetched again.
- Choose **Only new messages** to extend catalogued chronological, unpartitioned exports. When existing exports resolve, the app offers to export previously unseen forum posts separately. If there are no matches, pick an existing export or use Export for the initial run. JSON merging rejects duplicate message IDs. Run the converter again after updates.
- Standalone command line example in PowerShell

```powershell
.\ForumArchive.exe "D:\Guides" "D:\Knowledge" --copy-media
```

## What changed

- The old dashboard fetched the channel list twice and scanned threads across the server before displaying it. With All selected, the user-account path searched both active and archived posts per eligible channel. Even successful responses could trigger an immediate sleep. The dashboard now opens the first server without scanning threads or loading private conversations first.
- Discovery is on demand. The per-client caches hold server channels, roles and members for five minutes and post lists and active bot threads for 30 seconds. Signing in again creates a fresh client. Bot forum scans skip private archive endpoints. Paging guards catch stalled cursors and overlapping pages.
- Requests share Discord bucket and global deadlines. Exhausted successful responses return immediately. Later affected requests wait. Hard limits respect retry headers and fractional JSON retry_after values. Parallelism in the desktop exporter is capped at eight. Leave rate-limit preferences on Respect all.
- NuGet reported no newer same-minor patch versions for the GUI and core projects on the configured sources. The offline helper is packaged with PyInstaller 6.16.0 and Python 3.13.
- Progress tracks remaining posts, estimated time after the first completion and average downloaded media KiB/s. Post progress updates avoid rescanning every selected post. JSON preserves owner and applied tag IDs and names where available.
- The converter processes one discussion at a time and streams JSONL, CSV and SQLite. It resolves overlapping snapshots by export time, preserves source paths and highlights missing starters. The HTML view displays escaped discussion text. Use the main app for rendered rich media.
- Compared with [upstream](https://github.com/Tyrrrz/DiscordChatExporter), this keeps the [parent fork's](https://github.com/arandomhooman/DiscordChatExporter) continuation, catalog and SQLite support. [Discrub](https://github.com/prathercc/discrub) was a reference for bulk selection and presets. Scheduling follows [Discord's rate-limit documentation](https://docs.discord.com/developers/topics/rate-limits).

## Limits and verification

- Only accessible content can be archived. Deleted or hidden originals, missing permissions and expired remote URLs can leave gaps. Forum discovery uses paged snapshots. Threads moving while pages load can be missed. Refresh after the cache expires. The existing user-account search endpoint is unofficial. Discord prohibits automating personal accounts.
- Incremental updates do not reconcile old edits, deletions, reactions or metadata-only changes. Continue uses the last asset download preference for forums. Changing options or titles can require a fresh export. Reuse matches normalized URLs within a shared directory. Offline media copying also hashes file contents. JSONL retains original file references.
- The converter needs disk space for generated files and memory for the largest post and its partitions. Use a fresh output folder to exclude stale unindexed pages. Treat community messages as untrusted data and review before sharing with an AI provider.
- Tests use synthetic data and simulated Discord responses. No live authenticated Discord session was tested. The Windows workflow runs offline .NET and Python tests, publishes self-contained x64 binaries, checks GUI startup and converts a sample archive. The standalone scale check is `python -m tests.forum_scale 1500` from the source directory. The Windows package is unsigned.
