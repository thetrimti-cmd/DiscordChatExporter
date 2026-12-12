#!/usr/bin/env python3
"""Build a local, AI-readable forum archive from DiscordChatExporter JSON files.

No credentials, network requests, or external Python dependencies. Source exports are read-only.
"""
import argparse
from collections import defaultdict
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
    return lines + [""]


def archive(input_dir, output_dir, copy_media=False, include_channels=False):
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
        groups[(gid, cid)].append((one_line(data.get("exportedAt")), source, guild, channel, messages))

    if not groups:
        raise ValueError("No matching DiscordChatExporter JSON exports found. Try --include-channels.")
    index = []
    jsonl = []
    for (gid, cid), records in sorted(groups.items()):
        records.sort(key=lambda r: (r[0], r[1].stat().st_mtime_ns, str(r[1])))
        _, _, guild, channel, _ = records[-1]
        messages_by_id = {}
        for _, source, _, _, messages in records:
            for message in messages:
                if isinstance(message, dict) and (mid := snowflake(message.get("id"))):
                    messages_by_id[mid] = (message, source)
        ordered = sorted(messages_by_id.values(), key=lambda pair: int(pair[0]["id"]))
        doc = output / "posts" / f"{gid}-{cid}.md"
        title = one_line(channel.get("name")) or cid
        parent = one_line(channel.get("category"))
        starter = snowflake(channel.get("starterMessageId"))
        # Classic forum exports predate starter metadata; a matching ID is definitive.
        if starter is None and channel.get("type") in THREAD_TYPES and cid in messages_by_id:
            starter = cid
        starter_found = starter is not None and starter in messages_by_id
        lines = [f"# {title}", "", f"Server: {one_line(guild.get('name'))}", f"Parent: {parent}",
                 f"Discord: https://discord.com/channels/{gid}/{cid}",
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
            jsonl.append(json.dumps({"guildId": gid, "channelId": cid, "channelName": title,
                                     "source": source.relative_to(root).as_posix(),
                                     "isOriginalPost": bool(starter_found and mid == starter),
                                     "message": message}, ensure_ascii=False))
        atomic_write(doc, "\n".join(lines))
        index.append({"guildId": gid, "channelId": cid, "guild": guild.get("name"), "parent": parent,
                      "title": title, "type": channel.get("type"), "archived": channel.get("isArchived"),
                      "messages": len(ordered), "starterPresent": starter_found,
                      "path": doc.relative_to(output).as_posix()})

    atomic_write(output / "index.json", json.dumps(index, indent=2, ensure_ascii=False) + "\n")
    atomic_write(output / "messages.jsonl", "\n".join(jsonl) + "\n")
    lines = ["# Discord archive", "", f"Posts/channels: {len(index)}", "",
             "Local export only. Keep the source exports for full media and metadata.", ""]
    for entry in sorted(index, key=lambda e: (str(e["guild"]), e["parent"], e["title"].casefold())):
        lines.append(f"- [{label(entry['title'])}]({entry['path']}) — {entry['messages']} messages ({entry['parent']})")
    atomic_write(output / "index.md", "\n".join(lines) + "\n")
    return index, errors


def main():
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
