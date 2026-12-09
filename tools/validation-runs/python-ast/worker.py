#!/usr/bin/env python3
"""Offline, AST-only evidence worker; still a validation tool, not a Core runtime."""
import ast
import json
import sys

PROTOCOL = 1
MAX_FRAME = 1024 * 1024
MAX_SOURCE = 240_000
MAX_ROWS = 4_096
MAX_SCOPE = 16


def unique_fields(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate field")
        result[key] = value
    return result


def refuse_constant(_):
    raise ValueError("unsupported JSON value")


def declarations(tree):
    rows = []

    def put(row):
        if len(rows) >= MAX_ROWS:
            raise OverflowError
        rows.append(row)

    def visit(body, scope=()):
        for node in body:
            span = {"line": node.lineno, "endLine": node.end_lineno}
            if isinstance(node, (ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
                kind = ("class" if isinstance(node, ast.ClassDef)
                        else "async-function" if isinstance(node, ast.AsyncFunctionDef) else "function")
                put({"kind": kind, "name": node.name, "scope": ".".join(scope), **span})
                if isinstance(node, ast.ClassDef):
                    if len(scope) >= MAX_SCOPE:
                        raise OverflowError
                    visit(node.body, (*scope, node.name))
            elif isinstance(node, (ast.Import, ast.ImportFrom)):
                module = node.module if isinstance(node, ast.ImportFrom) else None
                level = node.level if isinstance(node, ast.ImportFrom) else 0
                for item in node.names:
                    put({"kind": "import", "name": item.name, "alias": item.asname,
                         "module": module, "level": level, "scope": ".".join(scope), **span})

    visit(tree.body)
    return rows


def handle(frame):
    if len(frame) > MAX_FRAME:
        return {"id": None, "status": "invalid_request"}
    try:
        request = json.loads(frame.decode("utf-8"), object_pairs_hook=unique_fields,
                             parse_constant=refuse_constant)
        if not isinstance(request, dict) or set(request) != {"protocol", "id", "source"}:
            raise ValueError
        protocol, request_id, source = request["protocol"], request["id"], request["source"]
        if type(protocol) is not int or protocol != PROTOCOL or type(request_id) is not int:
            raise ValueError
        if not 1 <= request_id <= 2_147_483_647 or not isinstance(source, str):
            raise ValueError
        if len(source) > MAX_SOURCE or len(source.encode("utf-8")) > MAX_SOURCE:
            raise ValueError
    except (ValueError, RecursionError):
        return {"id": None, "status": "invalid_request"}

    try:
        # Parse inert source text. There is no import, evaluation, source file access,
        # installation or execution of the analyzed project.
        tree = ast.parse(source, filename="<source>", mode="exec", type_comments=True)
        return {"id": request_id, "status": "ok", "pythonMinor": sys.version_info.minor,
                "rows": declarations(tree)}
    except (SyntaxError, ValueError):
        return {"id": request_id, "status": "syntax_error"}
    except (RecursionError, OverflowError):
        return {"id": request_id, "status": "limit"}


def serve(input_stream, output_stream):
    while frame := input_stream.readline(MAX_FRAME + 1):
        if len(frame) > MAX_FRAME or not frame.endswith(b"\n"):
            output_stream.write(b'{"id":null,"status":"invalid_request"}\n')
            return 2
        response = handle(frame)
        encoded = json.dumps(response, ensure_ascii=True, separators=(",", ":")).encode("ascii")
        if len(encoded) + 1 > MAX_FRAME:
            encoded = json.dumps({"id": response["id"], "status": "limit"},
                                 separators=(",", ":")).encode("ascii")
        output_stream.write(encoded + b"\n")
        output_stream.flush()
        if response["id"] is None:
            return 2
    return 0


if __name__ == "__main__":
    if sys.version_info[:2] not in ((3, 12), (3, 15)):
        # The fixture measures 3.12 separately. A verified Windows trial
        # can use 3.15 and reports that parser minor in each successful reply.
        raise SystemExit(2)
    raise SystemExit(serve(sys.stdin.buffer, sys.stdout.buffer))
