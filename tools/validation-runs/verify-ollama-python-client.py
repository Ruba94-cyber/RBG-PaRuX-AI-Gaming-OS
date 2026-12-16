#!/usr/bin/env python3
"""Exercise PaRuX through the pinned upstream Ollama Python SDK, never a cloud host."""
from __future__ import annotations

import argparse
from contextlib import contextmanager
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import re
import sys
import tempfile
import time
from urllib.parse import urlsplit

WHEEL = "ollama-0.6.5-py3-none-any.whl"
WHEEL_SIZE = 16955
WHEEL_SHA256 = "0f728db8cfe36eb84e7b0cecdc320033dd6a9ccd4444fd0fdb82fd06c07fca8c"
PROMPT = "Reply with the single word OLLAMA."
TOKEN_VARIABLE = "PARUX_OLLAMA_ACCEPTANCE_BEARER"


def literal_loopback(value: str) -> str:
    try:
        if any(character.isspace() or ord(character) < 32 for character in value):
            raise ValueError
        destination = urlsplit(value)
        if (destination.scheme != "http" or destination.hostname is None
                or not ipaddress.ip_address(destination.hostname).is_loopback
                or destination.port not in range(1, 65536) or destination.username is not None
                or destination.password is not None or destination.path not in ("", "/")
                or destination.query or destination.fragment):
            raise ValueError
    except (TypeError, ValueError):
        raise argparse.ArgumentTypeError("Use an explicit HTTP loopback host and port, with no path or credentials.") from None
    return destination.geturl().rstrip("/")


@contextmanager
def load_pinned_client(wheel: Path):
    if wheel.name != WHEEL or "ollama" in sys.modules:
        raise ValueError("An exact clean SDK wheel is required.")
    with wheel.open("rb") as source:
        payload = source.read(WHEEL_SIZE + 1)
    if len(payload) != WHEEL_SIZE or hashlib.sha256(payload).hexdigest() != WHEEL_SHA256:
        raise ValueError("SDK wheel integrity check failed.")
    # Import from the verified wheel without installing or resolving anything online.
    # An owner must supply the separate installed httpx and pydantic dependencies.
    with tempfile.TemporaryDirectory(prefix="parux-ollama-sdk-") as directory:
        trusted_copy = Path(directory) / WHEEL
        with trusted_copy.open("xb") as target:
            target.write(payload)
        sys.path.insert(0, str(trusted_copy))
        try:
            # The SDK builds a default client at import. Do not let it inherit
            # ambient proxy, endpoint or account settings, even if never used.
            ambient_names = {"http_proxy", "https_proxy", "all_proxy", "no_proxy", "ollama_host", "ollama_api_key"}
            ambient = {k: v for k, v in os.environ.items() if k.lower() in ambient_names}
            try:
                for key in ambient:
                    os.environ.pop(key)
                os.environ["OLLAMA_HOST"] = "http://127.0.0.1:11434"
                from ollama import Client
            finally:
                os.environ.pop("OLLAMA_HOST", None)
                os.environ.update(ambient)
            yield Client
        finally:
            sys.path.pop(0)


def verify_parux_identity(identity_client) -> None:
    with identity_client.stream("GET", "/api/parux/capabilities") as response:
        response.raise_for_status()
        payload = bytearray()
        for block in response.iter_bytes(chunk_size=4096):
            if len(payload) + len(block) > 16_384:
                raise ValueError("Invalid protocol identity")
            payload.extend(block)
    identity = json.loads(payload)
    if (not isinstance(identity, dict) or identity.get("implementation") != "PaRuX"
            or identity.get("protocol") != "ollama-compatible" or type(identity.get("schema_version")) is not int
            or identity["schema_version"] < 1):
        raise ValueError("The target has not identified the PaRuX compatibility surface.")


def exercise(client, identity_client, model: str, live: bool) -> list[dict]:
    cases: list[dict] = []

    def step(name, work):
        start = time.monotonic()
        try:
            work()
        except Exception as failure:
            # Raw SDK errors may include response payloads, local paths, or credentials.
            cases.append({"check": name, "status": "FAIL", "reason": type(failure).__name__[:64]})
        else:
            cases.append({"check": name, "status": "PASS", "elapsed_ms": round((time.monotonic() - start) * 1000)})

    def verify_list():
        if not isinstance(client.list().models, list):
            raise ValueError("Invalid tags")

    def verify_processes():
        if not isinstance(client.ps().models, list):
            raise ValueError("Invalid processes")

    def verify_show():
        if "completion" not in (client.show(model).capabilities or []):
            raise ValueError("Model does not advertise completion")

    def verify_rejected_selector(selector, expected_status):
        try:
            client.show(selector)
        except Exception as failure:
            # The Ollama SDK surfaces HTTP failures as ResponseError with its
            # status_code; a parser, timeout or transport failure is not proof.
            observed = getattr(failure, "status_code", None)
            if type(observed) is int and observed == expected_status:
                return
        raise ValueError("Model selector did not receive the expected rejection")

    def verify_owner_scope():
        # Same scoped key and numeric loopback already admitted by identity.
        # Never read an owner response body, even if the scope unexpectedly leaks.
        with identity_client.stream("GET", "/api/v1/conversations") as response:
            if response.status_code not in (401, 403):
                raise ValueError("Provider key was not denied at the owner boundary")

    def verify_live_frame(output):
        # The SDK exposes the compatibility alias, not a loaded-file receipt.
        # Don't count a different alias or an indeterminate lifecycle as evidence.
        if output.model != model or type(output.done) is not bool:
            raise ValueError("Unexpected model alias or response lifecycle")

    def verify_text_completion(output):
        # The small token cap may legitimately finish with length. Older
        # bridges omit the reason, but an explicit failure must not pass.
        if output.done is not True or output.done_reason not in (None, "stop", "length"):
            raise ValueError("No complete reply")

    def verify_buffered():
        output = client.chat(model=model, messages=[{"role": "user", "content": PROMPT}],
                             options={"num_predict": 16, "temperature": 0.0}, stream=False)
        verify_live_frame(output)
        verify_text_completion(output)
        if not (output.message.content or "").strip():
            raise ValueError("No complete reply")

    def verify_streamed():
        chunks = client.generate(model=model, prompt=PROMPT, options={"num_predict": 16, "temperature": 0.0},
                                 stream=True)
        finished = False
        has_output = False
        deadline = time.monotonic() + 60
        try:
            for index, chunk in enumerate(chunks):
                if finished or index >= 512 or time.monotonic() > deadline:
                    raise ValueError("Invalid stream termination")
                verify_live_frame(chunk)
                has_output = has_output or bool((chunk.response or "").strip())
                if chunk.done is True:
                    verify_text_completion(chunk)
                    finished = True
        finally:
            chunks.close()
        if not finished or not has_output:
            raise ValueError("No complete reply")

    def verify_client_close():
        # Closing the upstream SDK iterator closes its owned HTTP response.
        # This observes the client action, not GPU or server-side cancellation.
        chunks = client.generate(
            model=model, prompt="List the integers from 1 to 100, separated by spaces.",
            options={"num_predict": 128, "temperature": 0.0}, stream=True)
        deadline = time.monotonic() + 60
        try:
            for index, chunk in enumerate(chunks):
                if index >= 512 or time.monotonic() > deadline:
                    break
                verify_live_frame(chunk)
                if chunk.done is True:
                    break
                if chunk.done is False and (chunk.response or "").strip():
                    return
            raise ValueError("No active stream to close")
        finally:
            chunks.close()

    step("list_models", verify_list)
    step("running_models", verify_processes)
    step("show_completion_model", verify_show)
    step("whitespace_model", lambda: verify_rejected_selector(" ", 400))
    step("unknown_model", lambda: verify_rejected_selector("parux-test-absent-model", 404))
    step("owner_scope_rejected", verify_owner_scope)
    if live and all(case["status"] == "PASS" for case in cases):
        step("buffered_chat", verify_buffered)
        step("streamed_generate", verify_streamed)
        step("client_closes_active_stream", verify_client_close)
    else:
        status = "BLOCKED" if live else "NOT RUN"
        cases.extend([{"check": name, "status": status} for name in ("buffered_chat", "streamed_generate", "client_closes_active_stream")])
    return cases


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--wheel", type=Path, required=True, help=f"Path to the exact upstream {WHEEL}.")
    parser.add_argument("--host", type=literal_loopback, required=True, help="PaRuX loopback HTTP address and port.")
    parser.add_argument("--model", default="parux-main", choices=("parux-main",))
    parser.add_argument("--live-chat", action="store_true", help="Run three bounded synthetic local inference requests.")
    args = parser.parse_args()
    token = os.environ.get(TOKEN_VARIABLE, "")
    if not re.fullmatch(r"parux-sk-[A-Za-z0-9_-]{43}", token):
        print(json.dumps({"status": "BLOCKED", "reason": "scoped_parux_client_key_required"}))
        return 2
    try:
        with load_pinned_client(args.wheel) as client_type:
            import httpx

            headers = {"Authorization": "Bearer " + token}
            with httpx.Client(base_url=args.host, follow_redirects=False, trust_env=False, timeout=10.0,
                              headers=headers) as identity_client:
                verify_parux_identity(identity_client)
                client = client_type(host=args.host, follow_redirects=False, trust_env=False, timeout=20.0, headers=headers)
                cases = exercise(client, identity_client, args.model, args.live_chat)
    except Exception as failure:
        print(json.dumps({"status": "BLOCKED", "reason": type(failure).__name__[:64]}))
        return 2
    print(json.dumps({"sdk": "ollama==0.6.5", "checks": cases}, separators=(",", ":")))
    return 1 if any(case["status"] != "PASS" and case["status"] != "NOT RUN" for case in cases) else 0


if __name__ == "__main__":
    raise SystemExit(main())
