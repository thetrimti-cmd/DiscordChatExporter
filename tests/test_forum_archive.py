import json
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
            md = (out / "posts/1-100.md").read_text()
            self.assertIn("## Original post", md)
            self.assertIn("**Guide**", md)
            self.assertIn("edited reply", md)
            self.assertNotIn("old reply", md)
            self.assertIn("../assets/", md)
            self.assertEqual(len(list((out / "assets").iterdir())), 1)
            records = [json.loads(line) for line in (out / "messages.jsonl").read_text().splitlines()]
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
            self.assertIn("not confirmed", (out / "posts/1-100.md").read_text())
            self.assertFalse((out / "assets").exists())
            self.assertFalse(errors)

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
