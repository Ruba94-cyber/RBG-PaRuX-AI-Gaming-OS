"""Streaming chat benchmark against an OpenAI-compatible endpoint. Same prompts/params for every target.
Usage: python -I bench.py --label X --url http://127.0.0.1:1234/v1/chat/completions [--token-file f] [--model m] [--runs 5] --out out.json
Token (if any) is read from a file or env BENCH_TOKEN and never printed."""
import argparse, json, os, time, http.client, urllib.parse, random

def make_text(approx_tokens, nonce):
    # deterministic synthetic technical prose; ~1.3 tokens per word on average for this vocabulary
    import zlib
    rnd = random.Random(1234 if not os.environ.get("BENCH_VARY_BODY") else zlib.crc32(nonce.encode()))
    subj = ["the scheduler", "a cache line", "the allocator", "each worker thread", "the build pipeline", "the file watcher",
            "a retry policy", "the telemetry buffer", "the index shard", "a lock-free queue", "the render loop", "the config loader"]
    verb = ["flushes", "reconciles", "defers", "serialises", "revalidates", "compacts", "snapshots", "rebalances", "throttles", "audits"]
    obj = ["pending jobs", "stale entries", "partial writes", "idle connections", "dirty pages", "queued events", "orphaned handles", "batched requests"]
    tail = ["before the next tick", "under memory pressure", "when the budget is exhausted", "after a clean shutdown", "without blocking readers",
            "if the deadline has passed", "once the quorum agrees", "during the warm-up phase"]
    out = [f"[doc {nonce}]"]
    words = 0
    target_words = int(approx_tokens / 1.35)
    while words < target_words:
        s = f"{rnd.choice(subj).capitalize()} {rnd.choice(verb)} {rnd.choice(obj)} {rnd.choice(tail)}; note {rnd.randint(100,999)}."
        out.append(s); words += len(s.split())
    return " ".join(out)

PROMPTS = {
    "short": lambda n: "Explain in two sentences what a mutex is. (ref %s)" % n,
    "gen": lambda n: "Write a detailed 400-word explanation of how a hash table works, with an example. (ref %s)" % n,
    "1k": lambda n: make_text(1000, n) + "\n\nSummarize the notes above in exactly two sentences.",
    "4k": lambda n: make_text(4000, n) + "\n\nSummarize the notes above in exactly two sentences.",
    "big": lambda n: make_text(13000, n) + "\n\nSummarize the notes above in exactly two sentences.",
}

MAX_LINE_BYTES = 512 * 1024
MAX_STREAM_BYTES = 8 * 1024 * 1024

class StreamFramingError(Exception):
    pass


def stream_lines(response):
    """Retain the actual SSE delimiter and let HTTP decode transfer chunks."""
    pending = bytearray()
    total = 0
    # read1 avoids stalling first-token measurement to fill a read buffer.
    # Unlike HTTPResponse.readline's chunked peek(), it propagates IncompleteRead.
    while block := response.read1(4096):
        total += len(block)
        if total > MAX_STREAM_BYTES:
            raise StreamFramingError("stream_limit")
        start = 0
        while start < len(block):
            marker = block.find(b"\n", start)
            end = len(block) if marker < 0 else marker + 1
            if len(pending) + end - start > MAX_LINE_BYTES:
                raise StreamFramingError("stream_limit")
            pending.extend(block[start:end])
            if marker >= 0:
                yield bytes(pending)
                pending.clear()
            start = end
    if pending or response.length not in (0, None):
        raise StreamFramingError("stream_incomplete")


def one(url, token, model, prompt, max_tokens, extra):
    u = urllib.parse.urlparse(url)
    conn = http.client.HTTPConnection(u.hostname, u.port, timeout=300)
    body = {"messages": [{"role": "user", "content": prompt}], "stream": True, "temperature": 0, "seed": 7, "max_tokens": max_tokens,
            "stream_options": {"include_usage": True}}  # engines/APIs that honour it return a terminal usage frame
    if model: body["model"] = model
    body.update(extra)
    h = {"Content-Type": "application/json"}
    if token: h["Authorization"] = "Bearer " + token
    t0 = time.perf_counter()
    t_first_event = t_first_tok = t_last = None
    chunks = 0; timings = None; usage = None; ptxt = []
    done = False
    try:
        conn.request("POST", u.path, json.dumps(body), h)
        with conn.getresponse() as r:
            if r.status != 200:
                return {"error": f"HTTP {r.status}"}
            for line in stream_lines(r):
                line = line.strip()
                if not line:
                    continue
                if done:
                    return {"error": "trailing_stream_data"}
                if not line.startswith(b"data:"):
                    continue
                data = line[5:].strip()
                if data == b"[DONE]":
                    done = True
                    continue
                now = time.perf_counter()
                try:
                    j = json.loads(data)
                    if not isinstance(j, dict):
                        return {"error": "stream_malformed"}
                    if j.get("error") is not None:
                        return {"error": "stream_provider_error"}
                    if t_first_event is None:
                        t_first_event = now
                    if j.get("timings") is not None:
                        if not isinstance(j["timings"], dict):
                            return {"error": "stream_malformed"}
                        timings = j["timings"]
                    if j.get("usage") is not None:
                        if not isinstance(j["usage"], dict):
                            return {"error": "stream_malformed"}
                        if j["usage"]:
                            usage = j["usage"]
                    for c in j.get("choices", []):
                        d = c.get("delta", {})
                        piece = d.get("content") or d.get("reasoning_content")
                        if piece:
                            if not isinstance(piece, str):
                                return {"error": "stream_malformed"}
                            chunks += 1
                            if t_first_tok is None:
                                t_first_tok = now
                            t_last = now
                            if len(ptxt) < 40:
                                ptxt.append(piece)
                except (ValueError, TypeError, AttributeError, RecursionError):
                    return {"error": "stream_malformed"}
            if not done:
                return {"error": "stream_incomplete"}
            if t_first_tok is None:
                return {"error": "stream_no_output"}
    except StreamFramingError as exc:
        return {"error": str(exc)}
    except (OSError, http.client.HTTPException):
        return {"error": "stream_transport_failed"}
    finally:
        conn.close()
    t_end = time.perf_counter()
    res = {"ttft_ms": None if t_first_tok is None else (t_first_tok - t0) * 1000,
           "first_event_ms": None if t_first_event is None else (t_first_event - t0) * 1000,
           "total_ms": (t_end - t0) * 1000, "stream_chunks": chunks, "head": "".join(ptxt)[:80]}
    if t_first_tok is not None and t_last is not None and chunks > 1:
        res["client_decode_tps"] = (chunks - 1) / (t_last - t_first_tok)
    if timings:
        for k in ("prompt_n", "cache_n", "prompt_ms", "prompt_per_second", "predicted_n", "predicted_ms", "predicted_per_second"):
            res["srv_" + k] = timings.get(k)
    if usage: res["usage"] = usage
    # REAL decode speed: tokens the server itself counted (usage.completion_tokens, else timings.predicted_n), never chunk counts
    n_tok = (usage or {}).get("completion_tokens") or (timings or {}).get("predicted_n")
    res["tokens_source"] = "usage" if (usage or {}).get("completion_tokens") else ("timings" if n_tok else None)
    res["completion_tokens"] = n_tok
    if n_tok and n_tok > 1 and t_first_tok is not None and t_last is not None and t_last > t_first_tok:
        res["real_decode_tps"] = (n_tok - 1) / (t_last - t_first_tok)
    return res

if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--label", required=True); ap.add_argument("--url", required=True)
    ap.add_argument("--token-file"); ap.add_argument("--model", default="")
    ap.add_argument("--runs", type=int, default=5); ap.add_argument("--max-tokens", type=int, default=128)
    ap.add_argument("--lengths", default="short,1k,4k"); ap.add_argument("--extra", default="{}")
    ap.add_argument("--out", required=True); ap.add_argument("--warmup", type=int, default=1)
    a = ap.parse_args()
    token = os.environ.get("BENCH_TOKEN", "")
    if a.token_file: token = open(a.token_file, encoding="utf8").read().strip()
    extra = json.loads(a.extra)
    allres = []
    for ln in a.lengths.split(","):
        for i in range(-a.warmup, a.runs):
            nonce = "%s-%s-%d-%d" % (a.label, ln, i, random.randint(1000, 9999))  # unique prefix => no prompt-cache reuse
            r = one(a.url, token, a.model, PROMPTS[ln](nonce), a.max_tokens, extra)
            r.update({"label": a.label, "length": ln, "run": i, "warmup": i < 0})
            allres.append(r)
            print(a.label, ln, i, {k: (round(v, 1) if isinstance(v, float) else v) for k, v in r.items() if k in ("ttft_ms", "real_decode_tps", "client_decode_tps", "srv_prompt_n", "srv_predicted_per_second", "srv_cache_n", "error")}, flush=True)
    json.dump(allres, open(a.out, "w"), indent=1)
