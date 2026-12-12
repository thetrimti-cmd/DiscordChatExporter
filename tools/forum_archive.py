#!/usr/bin/env python3
"""Build a local, AI-readable forum archive from DiscordChatExporter JSON files.

No credentials, network requests, or external Python dependencies. Source exports are read-only.
"""
import argparse
from collections import defaultdict
from datetime import datetime, timezone
from contextlib import closing
import csv
import html
import sqlite3
import tempfile
import hashlib
import json
import os
from pathlib import Path
import shutil
import sys
from urllib.parse import quote, urlparse

THREAD_TYPES = {"GuildPublicThread", "GuildPrivateThread", "GuildNewsThread", 10, 11, 12}


def snowflake(value):
    text = str(value or "")
    return text if text.isascii() and text.isdigit() else None


def one_line(value):
    return " ".join(str(value or "").splitlines()).strip()


def label(value):
    # Escape generated Markdown link labels (the actual message text remains raw).
    return one_line(value).replace("\\", "\\\\").replace("[", "\\[").replace("]", "\\]")


def atomic_write(path, content):
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(content, encoding="utf-8")
    os.replace(tmp, path)


def link(url, name, source, root, dest, output, copy_media):
    if not isinstance(url, str) or not url:
        return ""
    parsed = urlparse(url)
    if parsed.scheme.lower() in {"http", "https"}:
        return f"[{label(name)}](<{quote(url, safe=':/?&=%+#;@!$*,~-') }>)"
    if parsed.scheme or parsed.netloc:
        return f"{label(name)} (unsupported asset URL)"
    candidate = (source.parent / url).resolve()
    if not candidate.is_relative_to(root) or not candidate.is_file():
        return f"{label(name)} (local asset unavailable)"
    if copy_media:
        digest = hashlib.sha256()
        with candidate.open("rb") as src:
            for block in iter(lambda: src.read(1024 * 1024), b""):
                digest.update(block)
        target = output / "assets" / (digest.hexdigest() + candidate.suffix.lower())
        target.parent.mkdir(parents=True, exist_ok=True)
        if not target.exists():
            tmp = target.with_suffix(target.suffix + ".tmp")
            shutil.copyfile(candidate, tmp)
            os.replace(tmp, target)
    else:
        target = candidate
    relative = os.path.relpath(target, dest.parent).replace(os.sep, "/")
    return f"[{label(name)}](<{quote(relative, safe='/.-_')}>)"


def message_lines(message, source, root, doc, output, copy_media, guild, channel):
    author = message.get("author") or {}
    mid = snowflake(message.get("id"))
    name = one_line(author.get("nickname") or author.get("name") or "Unknown author")
    lines = [f"### {name} — {one_line(message.get('timestamp'))}",
             f"Message: https://discord.com/channels/{guild}/{channel}/{mid}"]
    if message.get("timestampEdited"):
        lines.append(f"Edited: {one_line(message['timestampEdited'])}")
    reference = message.get("reference") or {}
    refid = snowflake(reference.get("messageId"))
    if refid:
        refchannel = snowflake(reference.get("channelId")) or channel
        refguild = snowflake(reference.get("guildId")) or guild
        lines.append(f"Reply/reference: https://discord.com/channels/{refguild}/{refchannel}/{refid}")
    lines += ["", str(message.get("contentRaw") if message.get("contentRaw") is not None else message.get("content") or ""), ""]
    for attachment in message.get("attachments") or []:
        value = link(attachment.get("url"), attachment.get("fileName") or "Attachment",
                     source, root, doc, output, copy_media)
        if value:
            lines.append("- Attachment: " + value)
    for embed in message.get("embeds") or []:
        if embed.get("title"):
            lines.append("**Embed:** " + one_line(embed["title"]))
        if embed.get("description"):
            lines.append(str(embed["description"]))
        if embed.get("url"):
            lines.append(link(embed["url"], "Embed source", source, root, doc, output, copy_media))
        for field in embed.get("fields") or []:
            lines.append(f"**{one_line(field.get('name'))}**: {field.get('value', '')}")
        media = list(embed.get("images") or [])
        for key in ("image", "thumbnail", "video"):
            if isinstance(embed.get(key), dict):
                media.append(embed[key])
        for asset in media:
            if isinstance(asset, dict) and asset.get("url"):
                value = link(asset["url"], "Embedded media", source, root, doc, output, copy_media)
                if value:
                    lines.append("- " + value)
    for sticker in message.get("stickers") or []:
        value = link(sticker.get("sourceUrl") or sticker.get("url"),
                     sticker.get("name") or "Sticker", source, root, doc, output, copy_media)
        if value:
            lines.append("- Sticker: " + value)
    for reaction in message.get("reactions") or []:
        emoji = reaction.get("emoji") or {}
        lines.append(f"- Reaction {one_line(emoji.get('name') or emoji.get('id'))} × {reaction.get('count', 0)}")
    return lines + [""]


def snapshot_time(value):
    try:
        stamp = datetime.fromisoformat(str(value).replace("Z", "+00:00"))
        return (stamp if stamp.tzinfo else stamp.replace(tzinfo=timezone.utc)).timestamp()
    except (ValueError, OverflowError, OSError):
        return 0


def cell(value):
    # Prevent spreadsheet formula execution when a CSV is opened directly.
    value = str(value or "")
    return "'" + value if value.lstrip().startswith(("=", "+", "-", "@")) else value


def archive(input_dir, output_dir, copy_media=False, include_channels=False):
    root, output = Path(input_dir).resolve(), Path(output_dir).resolve()
    if not root.is_dir() or root == output or root.is_relative_to(output):
        raise ValueError("Choose separate input and output folders.")
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output) as folder:
        stage = Path(folder)
        with closing(sqlite3.connect(stage / "archive.sqlite")) as db, \
                (stage / "messages.jsonl").open("w", encoding="utf-8") as rows, \
                (stage / "messages.csv").open("w", newline="", encoding="utf-8-sig") as sheet:
            db.executescript("""
                CREATE TABLE posts(guild_id TEXT, channel_id TEXT, title TEXT, metadata TEXT,
                    PRIMARY KEY(guild_id,channel_id));
                CREATE TABLE messages(guild_id TEXT, channel_id TEXT, message_id TEXT,
                    author TEXT, timestamp TEXT, content TEXT, reply_to TEXT, url TEXT, record TEXT,
                    PRIMARY KEY(guild_id,channel_id,message_id));
            """)
            table = csv.writer(sheet)
            table.writerow(["guildId", "channelId", "messageId", "title", "author", "timestamp",
                            "content", "replyTo", "url", "tags", "reactions"])
            result = convert(root, output, copy_media, include_channels, db, rows, table)
            db.commit()
        for name in ("archive.sqlite", "messages.jsonl", "messages.csv"):
            os.replace(stage / name, output / name)
        return result


def convert(input_dir, output_dir, copy_media, include_channels, db, rows, table):
    root, output = Path(input_dir).resolve(), Path(output_dir).resolve()
    if not root.is_dir() or root == output or root.is_relative_to(output):
        raise ValueError("Input must be a directory and output must be separate from its parents.")
    groups = defaultdict(list)
    errors = []
    for source in sorted(root.rglob("*.json")):
        if source.resolve().is_relative_to(output) or not source.resolve().is_relative_to(root):
            continue
        try:
            data = json.loads(source.read_text(encoding="utf-8-sig"))
        except (ValueError, OSError) as exc:
            errors.append(f"{source.relative_to(root)}: {exc}")
            continue
        if not isinstance(data, dict):
            continue
        guild, channel = data.get("guild"), data.get("channel")
        messages = data.get("messages")
        if not isinstance(guild, dict) or not isinstance(channel, dict) or not isinstance(messages, list):
            continue
        gid, cid = snowflake(guild.get("id")), snowflake(channel.get("id"))
        if not gid or not cid:
            continue
        if channel.get("type") not in THREAD_TYPES and not include_channels:
            continue
        # Later snapshots overwrite earlier copies of the same message; keep unique older messages.
        # Retain paths, not the entire message history of every forum.
        groups[(gid, cid)].append((snapshot_time(data.get("exportedAt")), source, guild, channel))

    if not groups:
        raise ValueError("No matching DiscordChatExporter JSON exports found. Try --include-channels.")
    index = []
    pages = []
    for (gid, cid), records in sorted(groups.items()):
        records.sort(key=lambda r: (r[0], r[1].stat().st_mtime_ns, str(r[1])))
        _, _, guild, channel = records[-1]
        messages_by_id = {}
        for _, source, _, _ in records:
            messages = json.loads(source.read_text(encoding="utf-8-sig"))["messages"]
            for message in messages:
                if isinstance(message, dict) and (mid := snowflake(message.get("id"))):
                    messages_by_id[mid] = (message, source)
        ordered = sorted(messages_by_id.values(), key=lambda pair: int(pair[0]["id"]))
        doc = output / "posts" / f"{gid}-{cid}.md"
        title = one_line(channel.get("name")) or cid
        parent = one_line(channel.get("category"))
        tags = channel.get("tags") or []
        tag_names = ", ".join(one_line(t.get("name") if isinstance(t, dict) else t) for t in tags)
        url = f"https://discord.com/channels/{gid}/{cid}"
        starter = snowflake(channel.get("starterMessageId"))
        # Classic forum exports predate starter metadata; a matching ID is definitive.
        if starter is None and channel.get("type") in THREAD_TYPES and cid in messages_by_id:
            starter = cid
        starter_found = starter is not None and starter in messages_by_id
        lines = [f"# {title}", "", f"Server: {one_line(guild.get('name'))}", f"Parent: {parent}",
                 f"Discord: {url}", f"Tags: {tag_names}", f"Archived: {channel.get('isArchived', 'unknown')}",
                 f"Messages: {len(ordered)}", f"Original post present: {'yes' if starter_found else 'not confirmed'}", ""]
        if starter_found:
            lines += ["## Original post", ""]
            message, source = messages_by_id[starter]
            lines += message_lines(message, source, root, doc, output, copy_media, gid, cid)
        lines += ["## Replies / conversation" if starter_found else "## Conversation", ""]
        for message, source in ordered:
            mid = str(message["id"])
            if not starter_found or mid != starter:
                lines += message_lines(message, source, root, doc, output, copy_media, gid, cid)
            author = message.get("author") or {}
            name = one_line(author.get("nickname") or author.get("name"))
            content = message.get("contentRaw") if message.get("contentRaw") is not None else message.get("content")
            reply = (message.get("reference") or {}).get("messageId")
            permalink = f"{url}/{mid}"
            record = json.dumps({
                "guildId": gid, "guildName": guild.get("name"), "channelId": cid,
                "channelName": title, "parentId": channel.get("categoryId"), "parent": parent,
                "archived": channel.get("isArchived"), "tags": tags, "ownerId": channel.get("ownerId"),
                "starterMessageId": starter, "starterPresent": starter_found,
                "source": source.relative_to(root).as_posix(), "url": permalink,
                "isOriginalPost": bool(starter_found and mid == starter), "message": message
            }, ensure_ascii=False)
            rows.write(record + "\n")
            db.execute("INSERT INTO messages VALUES (?,?,?,?,?,?,?,?,?)",
                       (gid, cid, mid, name, message.get("timestamp"), content, reply, permalink, record))
            table.writerow(map(cell, [gid, cid, mid, title, name, message.get("timestamp"), content,
                                     reply, permalink, tag_names, json.dumps(message.get("reactions") or [], ensure_ascii=False)]))
        atomic_write(doc, "\n".join(lines))
        page = doc.with_suffix(".html")
        atomic_write(page, '<!doctype html><meta charset="utf-8"><title>' + html.escape(title)
                     + '</title><style>body{font:16px system-ui;max-width:78ch;margin:3rem auto;padding:1rem}pre{white-space:pre-wrap;overflow-wrap:anywhere;font:inherit}</style>'
                     + '<a href="../index.html">All posts</a> · <a href="' + url + '">Discord</a><pre>'
                     + html.escape("\n".join(lines)) + '</pre>')
        pages.append(f'<li><a href="posts/{gid}-{cid}.html">{html.escape(title)}</a> · {html.escape(parent)} ({len(ordered)})</li>')
        index.append({"tags": tags, "url": url, "parentId": channel.get("categoryId"),
                      "ownerId": channel.get("ownerId"), "starterMessageId": starter, "guildId": gid, "channelId": cid, "guild": guild.get("name"), "parent": parent,
                      "title": title, "type": channel.get("type"), "archived": channel.get("isArchived"),
                      "messages": len(ordered), "starterPresent": starter_found,
                      "path": doc.relative_to(output).as_posix()})

        db.execute("INSERT INTO posts VALUES (?,?,?,?)", (gid, cid, title, json.dumps(index[-1], ensure_ascii=False)))

    atomic_write(output / "index.html", '<!doctype html><meta charset="utf-8"><title>Forum archive</title>'
                 + '<h1>Forum archive</h1><ul>' + "\n".join(pages) + '</ul>')
    atomic_write(output / "index.json", json.dumps(index, indent=2, ensure_ascii=False) + "\n")

    lines = ["# Discord archive", "", f"Posts/channels: {len(index)}", "",
             "Local export only. Keep the source exports for full media and metadata.", ""]
    for entry in sorted(index, key=lambda e: (str(e["guild"]), e["parent"], e["title"].casefold())):
        lines.append(f"- [{label(entry['title'])}]({entry['path']}) — {entry['messages']} messages ({entry['parent']})")
    atomic_write(output / "index.md", "\n".join(lines) + "\n")
    return index, errors


def main():
    if len(sys.argv) == 1 and getattr(sys, "frozen", False):
        from tkinter import Tk, filedialog, messagebox
        win = Tk()
        win.withdraw()
        folder = filedialog.askdirectory(title="Select folder of DiscordChatExporter JSON files")
        if not folder:
            return
        dest = filedialog.askdirectory(title="Choose a dedicated output folder. Prior archive files will be replaced.")
        if not dest:
            return
        copy = messagebox.askyesno("Local media", "Copy downloaded media into the archive?")
        try:
            entries, errors = archive(folder, dest, copy)
            messagebox.showinfo("Archive complete", f"{len(entries)} posts. {len(errors)} invalid files skipped.\n{dest}")
        except Exception as exc:
            messagebox.showerror("Archive failed", str(exc))
            sys.exit(1)
        return
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("input", help="Directory containing DCE JSON exports")
    parser.add_argument("output", help="Output directory (separate from source)")
    parser.add_argument("--copy-media", action="store_true", help="Copy referenced local assets into archive, deduplicated")
    parser.add_argument("--include-channels", action="store_true", help="Also include non-thread channels")
    args = parser.parse_args()
    try:
        index, errors = archive(args.input, args.output, args.copy_media, args.include_channels)
    except (OSError, ValueError) as exc:
        parser.exit(1, f"Archive failed: {exc}\n")
    print(f"Archived {len(index)} posts/channels and {sum(e['messages'] for e in index)} messages.")
    for error in errors:
        print(f"Skipped invalid JSON: {error}", file=sys.stderr)


if __name__ == "__main__":
    main()
