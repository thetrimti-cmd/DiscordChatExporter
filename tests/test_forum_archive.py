import json
import csv
import sqlite3
from contextlib import closing
from pathlib import Path
import tempfile
import unittest
from tools.forum_archive import archive


class ForumArchiveTests(unittest.TestCase):
    def test_full_post_partitions_deduplicated_and_media_copied(self):
        with tempfile.TemporaryDirectory() as base:
            root, out = Path(base) / "input", Path(base) / "output"
            root.mkdir()
            (root / "image.png").write_bytes(b"image")
            def write(name, timestamp, messages):
                (root / name).write_text(json.dumps({
                    "guild": {"id": "1", "name": "Test"},
                    "channel": {"id": "100", "name": "Guide", "type": "GuildPublicThread",
                                "category": "Builds", "starterMessageId": "100", "isArchived": True},
                    "exportedAt": timestamp, "messages": messages,
                }))
            first = {"id": "100", "contentRaw": "**Guide**", "author": {"name": "Alice"},
                     "attachments": [{"fileName": "image.png", "url": "image.png"}]}
            older = {"id": "101", "content": "old reply"}
            newer = {"id": "101", "content": "edited reply", "reference": {"messageId": "100"}}
            write("1.json", "2026-01-01", [older, first])
            write("2.json", "2026-01-02", [newer, {"id": "102", "content": "last reply"}])
            index, errors = archive(root, out, True)
            self.assertEqual(errors, [])
            self.assertEqual(index[0]["messages"], 3)
            self.assertTrue(index[0]["starterPresent"])
            md = (out / "posts/1-100.md").read_text(encoding="utf-8")
            self.assertIn("## Original post", md)
            self.assertIn("**Guide**", md)
            self.assertIn("edited reply", md)
            self.assertNotIn("old reply", md)
            self.assertIn("../assets/", md)
            self.assertEqual(len(list((out / "assets").iterdir())), 1)
            records = [json.loads(line) for line in (out / "messages.jsonl").read_text(encoding="utf-8").splitlines()]
            self.assertEqual([r["message"]["id"] for r in records], ["100", "101", "102"])
            self.assertTrue(records[0]["isOriginalPost"])

    def test_missing_starter_and_asset_escape_do_not_claim_complete(self):
        with tempfile.TemporaryDirectory() as base:
            root, out = Path(base) / "input", Path(base) / "output"
            root.mkdir()
            (Path(base) / "private.txt").write_text("do not copy")
            (root / "part.json").write_text(json.dumps({
                "guild": {"id": "1"}, "channel": {"id": "100", "type": "GuildPublicThread"},
                "messages": [{"id": "101", "content": "reply",
                              "attachments": [{"url": "../private.txt", "fileName": "private.txt"}]}],
            }))
            entries, errors = archive(root, out, True)
            self.assertFalse(entries[0]["starterPresent"])
            self.assertIn("not confirmed", (out / "posts/1-100.md").read_text(encoding="utf-8"))
            self.assertFalse((out / "assets").exists())
            self.assertFalse(errors)

    def test_repeatable_outputs_keep_tags_replies_and_safe_html_and_csv(self):
        with tempfile.TemporaryDirectory() as base:
            root, out = Path(base) / "input", Path(base) / "output"
            root.mkdir()
            post = {"guild": {"id": "2"}, "channel": {
                "type": 11, "name": "<script>Bad()</script>", "id": "91", "ownerId": "7",
                "tags": [{"id": "9", "name": "Mage"}], "category": "Guides", "categoryId": "3"},
                "messages": [{"id": "91", "content": "=2+2", "author": {"name": "Alice"},
                              "reactions": [{"emoji": {"name": "Like"}, "count": 9}]},
                             {"id": "92", "content": "Reply", "reference": {"messageId": "91"}}]}
            (root / "post.json").write_text(json.dumps(post))
            for _ in range(2):
                archive(root, out)
            with closing(sqlite3.connect(out / "archive.sqlite")) as db:
                self.assertEqual(db.execute("select count(*) from messages").fetchone()[0], 2)
                self.assertEqual(db.execute("select reply_to from messages where message_id='92'").fetchone()[0], "91")
            lines = (out / "messages.jsonl").read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(lines), 2)
            self.assertEqual(json.loads(lines[1])["url"], "https://discord.com/channels/2/91/92")
            self.assertEqual(json.loads(lines[1])["tags"][0]["name"], "Mage")
            with (out / "messages.csv").open(encoding="utf-8-sig") as f:
                self.assertEqual(next(csv.DictReader(f))["content"], "'=2+2")
            self.assertNotIn("<script>", (out / "posts/2-91.html").read_text(encoding="utf-8"))
            self.assertIn("Like × 9", (out / "posts/2-91.md").read_text(encoding="utf-8"))

    def test_non_thread_opt_in(self):
        with tempfile.TemporaryDirectory() as base:
            root, out = Path(base) / "input", Path(base) / "output"
            root.mkdir()
            (root / "channel.json").write_text(json.dumps({
                "guild": {"id": "1"}, "channel": {"id": "2", "type": "GuildTextChat"},
                "messages": [{"id": "3", "content": "announcement"}],
            }))
            with self.assertRaises(ValueError):
                archive(root, out)
            self.assertEqual(len(archive(root, out, include_channels=True)[0]), 1)


if __name__ == "__main__":
    unittest.main()
