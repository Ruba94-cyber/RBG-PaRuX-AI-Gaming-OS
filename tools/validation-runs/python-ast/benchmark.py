#!/usr/bin/env python3
"""Measure a fixed Python-only synthetic protocol cohort, not repository indexing."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import threading
import time

VARY = 128


def workload(index):
    n = index - 1
    member = n % VARY
    if n % 4 == 0:
        return (f"from .pkg_{member} import Item as Source\n"
                f"class Holder{member}[T]:\n    async def open(self): pass\n",
                ["Item", f"Holder{member}", "open"])
    if n % 4 == 1:
        return (f"import module_{member} as requested\n"
                f"def resolve_{member}(item): return item\n",
                [f"module_{member}", f"resolve_{member}"])
    if n % 4 == 2:
        return (f"class Api{member}:\n    class Inner:\n        def get(self): return None\n",
                [f"Api{member}", "Inner", "get"])
    return (f"@registered\nasync def job_{member}(value: str) -> str:\n    return value\n",
            [f"job_{member}"])


def report(files):
    digest = hashlib.sha256()
    rows = 0
    worker = Path(__file__).with_name("worker.py")
    started = time.perf_counter()
    with subprocess.Popen([sys.executable, "-I", "-S", "-B", str(worker)],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          stderr=subprocess.DEVNULL) as process:
        assert process.stdin is not None and process.stdout is not None
        deadline = threading.Timer(120.0, lambda: process.kill() if process.poll() is None else None)
        deadline.daemon = True
        deadline.start()
        try:
            for index in range(1, files + 1):
                source, expected = workload(index)
                frame = json.dumps({"protocol": 1, "id": index, "source": source},
                                   separators=(",", ":"), ensure_ascii=True).encode("ascii") + b"\n"
                digest.update(frame)
                process.stdin.write(frame)
                process.stdin.flush()
                reply_frame = process.stdout.readline(1024 * 1024 + 1)
                if len(reply_frame) > 1024 * 1024 or not reply_frame.endswith(b"\n"):
                    raise ValueError("the worker did not return a bounded reply frame")
                reply = json.loads(reply_frame)
                if (reply["id"] != index or reply["status"] != "ok"
                        or [row["name"] for row in reply["rows"]] != expected):
                    raise ValueError("unexpected worker result")
                rows += len(expected)
            process.stdin.close()
            if process.wait(timeout=10) != 0:
                raise ValueError("worker did not finish cleanly")
        except Exception:
            if process.poll() is None:
                process.kill()
            raise
        finally:
            deadline.cancel()
    seconds = time.perf_counter() - started
    return {"scope": "synthetic Python 3.12 worker protocol only; no repository storage or LSP",
            "sourceFiles": files, "declaredRows": rows, "corpusSha256": digest.hexdigest(),
            "workerSha256": hashlib.sha256(worker.read_bytes()).hexdigest(),
            "parser": ".".join(str(value) for value in sys.version_info[:3]),
            "elapsedSeconds": round(seconds, 4), "filesPerSecond": round(files / seconds, 2),
            "nativeWindowsAcceptance": "NOT RUN"}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--files", type=int, default=50_000)
    args = parser.parse_args()
    if not 1 <= args.files <= 50_000 or sys.version_info[:2] != (3, 12):
        parser.error("Use Python 3.12 and between 1 and 50000 synthetic files")
    print(json.dumps(report(args.files), indent=2))


if __name__ == "__main__":
    main()
