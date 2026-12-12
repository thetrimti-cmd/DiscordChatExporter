"""Offline end-to-end preservation and idempotence check. Run with python -m tests.forum_scale."""
import json
import sqlite3
import sys
from pathlib import Path
from tempfile import TemporaryDirectory
from contextlib import closing
from time import perf_counter
from tools.forum_archive import archive


def check(count=1000):
    with TemporaryDirectory() as d:
        root = Path(d) / "input"
        root.mkdir()
        output = Path(d) / "archive"
        for i in range(count):
            cid = 1000000000000000000 + 100 * i
            data = {"guild": {"id": "1"}, "channel": {
                "name": f"Build {i}", "type": 11, "id": str(cid), "categoryId": str(i % 3 + 2),
                "isArchived": i % 2 == 0, "tags": [{"id": "15", "name": "Guide"}]},
                "messages": [{"id": str(cid + j), "content": f"Content {j}",
                              "author": {"id": "8", "name": "Player"}} for j in range(10)]}
            (root / f"{i}.json").write_text(json.dumps(data))
        for run in range(2):
            start = perf_counter()
            index, errors = archive(root, output)
            assert len(index) == count and not errors
            assert all(row["starterPresent"] and row["messages"] == 10 for row in index)
            with closing(sqlite3.connect(output / "archive.sqlite")) as db:
                assert db.execute("select count(distinct message_id) from messages").fetchone()[0] == count * 10
            with (output / "messages.jsonl").open(encoding="utf8") as stream:
                assert sum(1 for _ in stream) == count * 10
            print(f"Run {run+1}: {count} posts, {count * 10} messages in {perf_counter() - start:.1f}s")


if __name__ == "__main__":
    check(int(sys.argv[1]) if len(sys.argv) > 1 else 1000)
