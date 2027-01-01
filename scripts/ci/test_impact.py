#!/usr/bin/env python3
"""Advisory (shadow-mode) test-impact prediction for MangaIngestWithUpscaling CI.

Port of the validated impact-v2 fast syntax-only heuristic (C#/Roslyn) to a
Python 3 stdlib-only script. It predicts which test methods a future
``--filter-method`` run would select for a commit range, using declaration
spans, per-declaration reference/string indexes and a depth-limited reverse
reference closure.

This is ADVISORY ONLY: it never filters or skips tests; every CI test job
still runs its full suite. The prediction is an over-eager set by design.

Usage:
    python3 scripts/ci/test_impact.py --repo <dir> --base <sha> --head <sha>
        --output <prediction.json> [--summary <markdown-file>]
        [--max-index N] [--max-depth N] [--workers N]

Diff is ``git -C <repo> diff -U0 --no-renames <base>...<head>`` (three-dot:
merge-base..head). The inventory is built from the working tree of <repo>
(in CI the job checks out the PR head before calling this script).

Schema of the output JSON (version 1):
    {
      "version": 1,
      "base": "<sha>", "head": "<sha>",
      "projects": {
        "<TestProjectName>": {
          "total_methods": int,
          "selected_count": int,
          "selected_methods": ["Namespace.Class.Method", ...]   # sorted
        }, ...
      },
      "totals": {"total_methods": int, "selected_methods": int},
      "fallbacks": ["<trigger string>", ...],   # deterministic order
      "changed_file_count": int,
      "duration_ms": int
    }
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import time

VERSION = 1

# ---------------------------------------------------------------------------
# name normalization (port of ImpactV2.Norm)
# ---------------------------------------------------------------------------

KEYWORDS = frozenset({
    # C# reserved keywords + common contextual keywords that never denote a
    # repo declaration name (exact port of ImpactV2.Norm.Keywords).
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char",
    "checked", "class", "const", "continue", "decimal", "default", "delegate",
    "do", "double", "else", "enum", "event", "explicit", "extern", "false",
    "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit",
    "in", "int", "interface", "internal", "is", "lock", "long", "namespace",
    "new", "null", "object", "operator", "out", "override", "params",
    "private", "protected", "public", "readonly", "ref", "return", "sbyte",
    "sealed", "short", "sizeof", "stackalloc", "static", "string", "struct",
    "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong",
    "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile",
    "while",
    # contextual keywords / accessor noise
    "async", "await", "get", "set", "add", "remove", "value", "when", "where",
    "yield", "partial", "init", "required", "var", "dynamic", "record", "file",
    "scoped", "nint", "nuint", "unmanaged", "notnull", "alias", "global",
})


def clean_name(raw):
    """Port of Norm.Clean: strip leading '@', require len>=3, drop keywords."""
    if raw is None:
        return None
    t = raw.lstrip("@")
    if len(t) < 3:
        return None
    if t in KEYWORDS:
        return None
    return t


# Roslyn's lexer emits dedicated keyword tokens (NotKeyword/AndKeyword/
# OrKeyword/WithKeyword) for these words in pattern and with-expression
# contexts; a repo-wide probe with the same Roslyn version the oracle uses
# (5.13.0) confirmed they never appear as IdentifierToken in this codebase,
# so the C# inventory never records them as refs. The lightweight lexer here
# cannot see that context, so they are dropped from C# ref collection only.
# impact-v2 scans razor files with a word regex (no token kinds) and keeps
# such words, so they must NOT join KEYWORDS (which also feeds razor and
# declaration-name cleaning).
_CS_LEXER_KEYWORDS = frozenset({"not", "and", "or", "with"})

# Roslyn lexes an attribute-target specifier ('[property: ...]', '[field: ...]')
# as a dedicated keyword token (PropertyKeyword/FieldKeyword/...), never an
# IdentifierToken, so target words are not refs. Probe-confirmed the target
# position is right after '[' AND followed by ':': '[property]' without the
# colon and 'z[property]' stay IdentifierTokens (and are collected), matching
# the prev=='[' and next==':' test used in _collect_refs_strings.
_CS_ATTR_TARGETS = frozenset({
    "assembly", "module", "field", "property", "method", "param", "return", "type",
})


# ---------------------------------------------------------------------------
# project graph (exact port of the impact-v2 tables)
# ---------------------------------------------------------------------------

PROJ_DIRS = {
    "MangaIngestWithUpscaling.Shared": "src/MangaIngestWithUpscaling.Shared",
    "MangaIngestWithUpscaling.Data": "src/MangaIngestWithUpscaling.Data",
    "MangaIngestWithUpscaling.Data.Sqlite": "src/MangaIngestWithUpscaling.Data.Sqlite",
    "MangaIngestWithUpscaling.Data.Postgres": "src/MangaIngestWithUpscaling.Data.Postgres",
    "MangaIngestWithUpscaling.RemoteWorker": "src/MangaIngestWithUpscaling.RemoteWorker",
    "MangaIngestWithUpscaling": "src/MangaIngestWithUpscaling",
    "MangaIngestWithUpscaling.DbMigrator": "tools/MangaIngestWithUpscaling.DbMigrator",
    "MangaIngestWithUpscaling.Shared.Tests": "test/MangaIngestWithUpscaling.Shared.Tests",
    "MangaIngestWithUpscaling.RemoteWorker.Tests": "test/MangaIngestWithUpscaling.RemoteWorker.Tests",
    "MangaIngestWithUpscaling.Tests": "test/MangaIngestWithUpscaling.Tests",
    "MangaIngestWithUpscaling.Tests.UI": "test/MangaIngestWithUpscaling.Tests.UI",
}

PROJ_REFS = {
    "MangaIngestWithUpscaling.Shared": [],
    "MangaIngestWithUpscaling.Data": ["MangaIngestWithUpscaling.Shared"],
    "MangaIngestWithUpscaling.Data.Sqlite": ["MangaIngestWithUpscaling.Data"],
    "MangaIngestWithUpscaling.Data.Postgres": ["MangaIngestWithUpscaling.Data"],
    "MangaIngestWithUpscaling.RemoteWorker": ["MangaIngestWithUpscaling.Shared"],
    "MangaIngestWithUpscaling": ["MangaIngestWithUpscaling.Shared", "MangaIngestWithUpscaling.Data",
                                  "MangaIngestWithUpscaling.Data.Sqlite", "MangaIngestWithUpscaling.Data.Postgres"],
    "MangaIngestWithUpscaling.DbMigrator": ["MangaIngestWithUpscaling", "MangaIngestWithUpscaling.Data",
                                            "MangaIngestWithUpscaling.Data.Sqlite", "MangaIngestWithUpscaling.Data.Postgres"],
    "MangaIngestWithUpscaling.Shared.Tests": ["MangaIngestWithUpscaling.Shared"],
    "MangaIngestWithUpscaling.RemoteWorker.Tests": ["MangaIngestWithUpscaling.RemoteWorker",
                                                    "MangaIngestWithUpscaling.Shared"],
    "MangaIngestWithUpscaling.Tests": ["MangaIngestWithUpscaling", "MangaIngestWithUpscaling.Shared",
                                       "MangaIngestWithUpscaling.RemoteWorker", "MangaIngestWithUpscaling.DbMigrator"],
    "MangaIngestWithUpscaling.Tests.UI": ["MangaIngestWithUpscaling", "MangaIngestWithUpscaling.Shared",
                                          "MangaIngestWithUpscaling.Tests"],
}

TEST_PROJECTS = ["MangaIngestWithUpscaling.Shared.Tests", "MangaIngestWithUpscaling.RemoteWorker.Tests",
                 "MangaIngestWithUpscaling.Tests", "MangaIngestWithUpscaling.Tests.UI"]
TEST_PROJECT_SET = frozenset(TEST_PROJECTS)


def build_affected_by_project():
    """Which test projects are affected by a change in project P (transitive)."""
    affected = {}
    for p in PROJ_DIRS:
        res = set()
        for t in TEST_PROJECTS:
            if t == p:
                res.add(t)
                continue
            seen = set()
            stack = [t]
            hit = False
            while stack and not hit:
                cur = stack.pop()
                if cur in seen:
                    continue
                seen.add(cur)
                for r in PROJ_REFS.get(cur, ()):
                    if r == p:
                        hit = True
                        break
                    stack.append(r)
            if hit:
                res.add(t)
        affected[p] = res
    return affected


def build_forward_closure():
    res = {}
    for p in PROJ_DIRS:
        out = {p}
        stack = list(PROJ_REFS.get(p, []))
        while stack:
            cur = stack.pop()
            if cur in out:
                continue
            out.add(cur)
            stack.extend(PROJ_REFS.get(cur, []))
        res[p] = out
    return res


AFFECTED_BY_PROJECT = build_affected_by_project()
FORWARD_CLOSURE = build_forward_closure()


def make_project_of(repo):
    """Longest matching project directory prefix (port of ProjectOfRel)."""
    repo_prefix = os.path.join(repo, "")

    def project_of_rel(rel):
        best = ""
        best_len = -1
        abs_path = repo_prefix + rel
        for name, rel_dir in PROJ_DIRS.items():
            d = os.path.join(repo, rel_dir) + os.sep
            if abs_path.startswith(d) and len(rel_dir) > best_len:
                best = name
                best_len = len(rel_dir)
        return best

    return project_of_rel


# ---------------------------------------------------------------------------
# C# lexer (lightweight; stdlib only)
#
# Produces a flat token stream comparable to Roslyn's DescendantTokens for the
# purposes of the inventory:
#   ('id', start, end, text)        identifier (verbatim @name included)
#   ('num', start, end, text)       numeric literal (span-exact; emitted so
#                                   declaration ends can land on the last
#                                   token before a separator, e.g. enum
#                                   member values)
#   ('str', start, end, value)      string literal with DECODED value (plain /
#                                   verbatim / raw; interpolated text tokens are
#                                   emitted separately as 'itext')
#   ('itext', start, end, value)    InterpolatedStringTextToken equivalent
#                                   (decoded text between holes)
#   ('punct', start, end, char)     single punctuation char ('=>' emitted as one)
# Whitespace, comments, char literals and numbers are consumed but not emitted.
#
# Span conventions verified against Roslyn:
#   - declaration spans start at the first token (attributes included), i.e.
#     they exclude leading trivia (indentation/comments/blank lines);
#   - string literal values are decoded (\n, \", \\, \uXXXX, \xXX; verbatim ""
#     -> "; raw strings: no escape processing, common indentation stripped);
#   - interpolated text tokens are decoded (escapes for $", ""-unescaping for
#     $@"); holes are lexed as normal tokens (their identifiers become refs).
# ---------------------------------------------------------------------------

_FAST_TOKEN_RE = re.compile(
    r"[ \t\r\n\v\f\u00a0\u2028\u2029\ufeff]+"          # whitespace
    r"|//[^\r\n]*"                                      # line comment
    r"|\"(?:\\.|[^\"\\\r\n])*\""                        # plain string (raw text)
    r"|[A-Za-z_\u0080-\uffff][A-Za-z0-9_\u0080-\uffff]*"  # identifier
    r"|[0-9][0-9a-zA-Z._]*"                             # numeric literal
    r"|=>|[{}()\[\],;=<>+\-*/%&|^!~?:.@$#']"            # punctuation
)

_WS_CHARS = " \t\r\n\v\f\u00a0\u2028\u2029\ufeff"


def _skip_block_comment(text, i):
    """i at '/*'; nested block comments; returns index after the comment."""
    n = len(text)
    depth = 1
    j = i + 2
    while j < n and depth > 0:
        c = text[j]
        if c == "/" and j + 1 < n and text[j + 1] == "*":
            depth += 1
            j += 2
        elif c == "*" and j + 1 < n and text[j + 1] == "/":
            depth -= 1
            j += 2
        else:
            j += 1
    return j


def _decode_escape(text, j):
    """Decode the escape sequence at text[j] == '\\'.

    Returns (char_or_None, new_index). new_index points past the sequence.
    None signals an unrecognized/invalid escape (caller keeps the raw char).
    """
    n = len(text)
    if j + 1 >= n:
        return None, n
    c = text[j + 1]
    simple = {"n": "\n", "r": "\r", "t": "\t", "\\": "\\", '"': '"', "'": "'",
              "0": "\0", "a": "\a", "b": "\b", "f": "\f", "v": "\v"}
    if c in simple:
        return simple[c], j + 2
    if c == "u" and j + 5 < n:
        try:
            return chr(int(text[j + 2:j + 6], 16)), j + 6
        except ValueError:
            return None, j + 2
    if c == "x" and j + 3 < n:
        try:
            return chr(int(text[j + 2:j + 4], 16)), j + 4
        except ValueError:
            return None, j + 2
    return None, j + 2


def _lex_regular_string(text, i, append, offset):
    """Plain "..." string at i. Returns next index; appends ('str', ...)."""
    n = len(text)
    j = i + 1
    parts = []
    while j < n:
        c = text[j]
        if c == "\\":
            ch, nj = _decode_escape(text, j)
            parts.append(ch if ch is not None else text[j + 1])
            j = nj
        elif c == '"':
            j += 1
            break
        else:
            parts.append(c)
            j += 1
    append(("str", offset + i, offset + j, "".join(parts)))
    return j


def _lex_verbatim_string(text, i, append, offset):
    """@"..." verbatim string at i (i at '@'). Returns next index."""
    n = len(text)
    j = i + 2
    parts = []
    while j < n:
        c = text[j]
        if c == '"':
            if j + 1 < n and text[j + 1] == '"':
                parts.append('"')
                j += 2
            else:
                j += 1
                break
        else:
            parts.append(c)
            j += 1
    append(("str", offset + i, offset + j, "".join(parts)))
    return j


def _lex_char_literal(text, i):
    """Consume a char literal at i (text[i] == quote handled by _TOKEN_RE, but
    escaped-quote chars need the manual path). Returns next index."""
    n = len(text)
    j = i + 1
    while j < n:
        c = text[j]
        if c == "\\":
            j += 2
        elif c == "'":
            return j + 1
        elif c == "\n":
            return i + 1  # malformed; degrade
        else:
            j += 1
    return n


def _nop_sink(tok):
    """Sink for scans that only need to skip over string literals."""


_HEX_DIGITS = "0123456789abcdefABCDEF_"
_BIN_DIGITS = "01_"


def _lex_number(text, i):
    """Numeric literal at i (text[i] is a digit). Returns end index.

    Covers decimal/hex/binary literals with optional fraction, exponent,
    digit separators and type suffixes. Spans are emitted as tokens because
    declaration ends are placed at the last token before a separator (enum
    member values: ``Pending = 0,`` spans through the literal).
    """
    n = len(text)
    j = i
    if text[j] == "0" and j + 1 < n and text[j + 1] in "xX":
        j += 2
        while j < n and text[j] in _HEX_DIGITS:
            j += 1
    elif text[j] == "0" and j + 1 < n and text[j + 1] in "bB":
        j += 2
        while j < n and text[j] in _BIN_DIGITS:
            j += 1
    else:
        while j < n and (text[j].isdigit() or text[j] == "_"):
            j += 1
        if j < n and text[j] == ".":
            if j + 1 < n and text[j + 1].isdigit():
                j += 1
                while j < n and (text[j].isdigit() or text[j] == "_"):
                    j += 1
            elif not (j + 1 < n and (text[j + 1].isalpha() or text[j + 1] == "_")):
                # trailing '.' of a decimal ('1.'); '1.Name' is member access
                j += 1
        if j < n and text[j] in "eE":
            k = j + 1
            if k < n and text[k] in "+-":
                k += 1
            if k < n and text[k].isdigit():
                j = k
                while j < n and (text[j].isdigit() or text[j] == "_"):
                    j += 1
    # type suffix
    while j < n and text[j] in "uUlLfFdDmM":
        j += 1
    return j


def _scan_hole(text, i, append, offset, verbatim=False):
    """Scan an interpolation hole starting just after '{' (text[i] != '{').

    The first ':' at depth 0 (not inside (), [] or a nested hole) introduces
    the format specifier: Roslyn lexes everything after it up to the closing
    '}' as a single InterpolatedStringTextToken instead of expression tokens
    (a depth-0 ':' cannot be a ternary colon there — CS8361 requires
    ternaries in holes to be parenthesized). Emits the hole contents as
    tokens; returns the index just past the '}'.
    """
    n = len(text)
    depth = 1
    inner = 0   # ()/[] depth inside the hole expression
    fmt = -1
    j = i
    closed = False
    while j < n:
        c = text[j]
        if fmt >= 0:
            # format text: raw until the first '}' closes the hole
            if c == "}":
                closed = True
                break
            j += 1
            continue
        if c == '"':
            # a bare '"' starts a regular string; '' is an EMPTY regular
            # string, not verbatim (verbatim needs the '@' prefix)
            j = _lex_regular_string(text, j, _nop_sink, offset)
            continue
        if c == "{":
            depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0:
                closed = True
                break
        elif depth == 1:
            if c in "([":
                inner += 1
            elif c in ")]":
                inner -= 1
            elif c == ":" and inner == 0:
                fmt = j
        j += 1
    if fmt < 0:
        # re-lex the hole body as real tokens (ids must become refs, strings str)
        _tokenize_range(text, i, j, offset, append)
    else:
        _tokenize_range(text, i, fmt, offset, append)
        val = _decode_interp_text(text[fmt + 1:j], verbatim)
        if val:
            append(("itext", offset + fmt + 1, offset + j, val))
    return (j + 1) if closed else j


def _lex_interpolated(text, i, append, offset):
    """Interpolated string ($"", @$"", $@"") at i. Returns next index.

    Text segments become 'itext' tokens (decoded); holes are lexed as ordinary
    tokens via _scan_hole.
    """
    n = len(text)
    start = i
    verbatim = False
    if text[i] == "$":
        i += 1
        if i < n and text[i] == "@":
            verbatim = True
            i += 1
    else:  # @$"
        verbatim = True
        i += 1
    if i >= n or text[i] != '"':
        append(("punct", offset + start, offset + start + 1, text[start]))
        return start + 1
    i += 1  # past opening quote
    seg_parts = []
    seg_start = i
    while i < n:
        c = text[i]
        if c == '"':
            if verbatim:
                if i + 1 < n and text[i + 1] == '"':
                    seg_parts.append('"')
                    i += 2
                    continue
                i += 1
                break
            i += 1
            break
        if c == "\\":
            seg_parts.append(text[i:i + 2])
            i += 2
            continue
        if c == "{":
            if i + 1 < n and text[i + 1] == "{":
                seg_parts.append("{")
                i += 2
                continue
            # flush the accumulated text segment before the hole
            if seg_parts:
                val = _decode_interp_text("".join(seg_parts), verbatim)
                append(("itext", offset + seg_start, offset + i, val))
                seg_parts = []
            i = _scan_hole(text, i + 1, append, offset, verbatim)
            seg_start = i
            continue
        if c == "}":
            if i + 1 < n and text[i + 1] == "}":
                seg_parts.append("}")
                i += 2
                continue
            seg_parts.append("}")
            i += 1
            continue
        seg_parts.append(c)
        i += 1
    if seg_parts:
        val = _decode_interp_text("".join(seg_parts), verbatim)
        append(("itext", offset + seg_start, offset + i, val))
    return i


def _decode_interp_text(raw, verbatim):
    """Decode an interpolated-string text segment.

    verbatim: only ""-unescaping happens (already applied during scanning).
    otherwise: backslash escapes are processed (already captured raw).
    """
    if verbatim:
        return raw
    out = []
    j = 0
    n = len(raw)
    while j < n:
        if raw[j] == "\\":
            ch, nj = _decode_escape(raw, j)
            out.append(ch if ch is not None else raw[j + 1])
            j = nj
        else:
            out.append(raw[j])
            j += 1
    return "".join(out)


def _lex_raw_string(text, i, append, offset):
    r"""Raw string literal (triple-quote form; optional $/+ prefix already
    consumed by the dispatcher which passes i at the first quote).
    Returns next index.

    Multi-line form (newline right after the delimiter): the newline is
    dropped, the common leading whitespace of all content lines plus the
    closing-delimiter line is stripped, no escape sequences are processed.
    Single-line form (content on the same line): value runs to the closing
    delimiter run.
    """
    n = len(text)
    q = text[i]
    run = i
    while run < n and text[run] == q:
        run += 1
    delim = run - i
    body = run
    if body < n and text[body] in "\r\n":
        # multi-line: skip the first line break
        if text[body] == "\r" and body + 1 < n and text[body + 1] == "\n":
            body += 2
        else:
            body += 1
        # find the closing delimiter: a run of exactly delim quotes
        close = -1
        j = body
        while j < n:
            if text[j] == q:
                r = j
                while r < n and text[r] == q:
                    r += 1
                if r - j == delim:
                    close = j
                    break
                j = r
            else:
                j += 1
        if close < 0:
            close = n
        raw_content = text[body:close]
        lines = raw_content.split("\n")
        # normalize \r at line ends
        if lines and lines[-1].endswith("\r"):
            lines[-1] = lines[-1][:-1]
        lines = [ln[:-1] if ln.endswith("\r") else ln for ln in lines]
        # the last line is the closing-delimiter line; if it is all whitespace
        # it only contributes its indentation to the common prefix
        closing_ws = None
        if len(lines) > 1 and lines[-1].strip() == "":
            closing_ws = lines[-1]
            lines = lines[:-1]
        prefix_ws = []
        for ln in lines:
            stripped = ln.lstrip(" \t")
            if stripped == "":
                continue  # blank lines do not constrain the prefix
            ws = ln[:len(ln) - len(stripped)]
            prefix_ws.append(ws)
        if closing_ws is not None:
            prefix_ws.append(closing_ws)
        common = min(prefix_ws, key=len) if prefix_ws else ""
        out_lines = [ln[len(common):] if ln.startswith(common) else ln.lstrip()
                     for ln in lines]
        value = "\n".join(out_lines)
        append(("str", offset + i, offset + close + delim, value))
        return close + delim
    # single-line raw string: ends at the closing delimiter. Roslyn: the
    # content cannot contain a run of >= delim quotes, so the first run of
    # >= delim quotes closes the literal (CS8998 otherwise).
    j = body
    while j < n:
        if text[j] == q:
            r = j
            while r < n and text[r] == q:
                r += 1
            if r - j >= delim:
                append(("str", offset + i, offset + r, text[body:j]))
                return r
            j = r
        else:
            j += 1
    # unterminated: degrade to end of line
    while j < n and text[j] not in "\r\n":
        j += 1
    append(("str", offset + i, offset + j, text[body:j]))
    return j


def _scan_raw_hole(text, i, dollars, n):
    """Scan a raw-interpolation hole body starting just past its opening run
    of `dollars` '{'. Returns the index of the FIRST '}' of the closing run
    (the end of the expression body); any extra '}' beyond `dollars` belong
    to the surrounding literal text (Roslyn emits them as text tokens).
    Strings inside the expression are skipped; '{'/'}' are depth-tracked so
    nested braces don't end the hole early."""
    depth = 0
    j = i
    while j < n:
        c = text[j]
        if c == '"':
            if j + 1 < n and text[j + 1] == '"':
                j = _lex_verbatim_string(text, j, _nop_sink, 0)
            else:
                j = _lex_regular_string(text, j, _nop_sink, 0)
            continue
        if c == "{":
            depth += 1
            j += 1
            continue
        if c == "}":
            if depth == 0:
                r = j
                while r < n and text[r] == "}":
                    r += 1
                if r - j >= dollars:
                    return j
                j += 1
                continue
            depth -= 1
            j += 1
            continue
        j += 1
    return n


def _raw_common_prefix(lines, closing_ws):
    """Common leading-whitespace prefix of raw-string content lines, mirroring
    Roslyn: blank lines do not constrain; the closing-delimiter line's
    whitespace (when all-whitespace) does. Returns the prefix string."""
    prefix_ws = []
    for ln in lines:
        stripped = ln.lstrip(" \t")
        if stripped == "":
            continue
        prefix_ws.append(ln[:len(ln) - len(stripped)])
    if closing_ws is not None:
        prefix_ws.append(closing_ws)
    return min(prefix_ws, key=len) if prefix_ws else ""


def _lex_raw_interpolated(text, i, dollars, append, offset):
    # Raw interpolated string at i (i at the first '$'). Returns the next index.
    # `dollars` consecutive '{' open a hole, `dollars` consecutive '}' close it.
    # Text segments become 'itext' tokens; hole bodies are re-lexed as ordinary
    # tokens (their identifiers become refs). No escape sequences are processed.
    # Multi-line form drops the newline after the opening delimiter and strips
    # the common leading whitespace (closing-delimiter line included).
    n = len(text)
    i += dollars  # past the '$' run
    q = text[i]
    run = i
    while run < n and text[run] == q:
        run += 1
    delim = run - i
    body = run
    multi = body < n and text[body] in "\r\n"
    if multi:
        if text[body] == "\r" and body + 1 < n and text[body + 1] == "\n":
            content_start = body + 2
        else:
            content_start = body + 1
    else:
        content_start = body

    # Scan for the closing delimiter, tracking holes so quotes/braces inside
    # them do not end the literal early. Collect (kind, start, end) segments.
    segs = []
    j = content_start
    seg_start = j
    end_pos = n
    close_pos = n
    while j < n:
        c = text[j]
        if c == q:
            r = j
            while r < n and text[r] == q:
                r += 1
            if r - j == delim:
                close_pos = j
                # The last text segment must exclude the structural newline +
                # closing-delimiter indentation that precedes the delimiter.
                text_end = j
                if multi:
                    k = j
                    while k - 1 >= content_start and text[k - 1] in " \t":
                        k -= 1
                    if k - 1 >= content_start and text[k - 1] == "\n":
                        text_end = k - 1
                    elif (k - 2 >= content_start and text[k - 2] == "\r"
                            and text[k - 1] == "\n"):
                        text_end = k - 2
                if text_end > seg_start:
                    segs.append(("text", seg_start, text_end))
                end_pos = r
                break
            j = r
            continue
        if c == "{":
            r = j
            while r < n and text[r] == "{":
                r += 1
            if r - j >= dollars:
                if j > seg_start:
                    segs.append(("text", seg_start, j))
                he = _scan_raw_hole(text, r, dollars, n)
                segs.append(("hole", r, he))
                # skip exactly `dollars` closing braces; any extra '}' in a
                # longer run is literal text for the scanner below
                j = min(he + dollars, n)
                seg_start = j
                continue
            j = r
            continue
        j += 1
    else:
        if j > seg_start:
            segs.append(("text", seg_start, j))
        end_pos = j

    # Common-indentation prefix over the raw content (closing-delimiter line
    # indentation included when it is all whitespace), mirroring Roslyn.
    if multi:
        raw_content = text[content_start:close_pos]
        lines = raw_content.split("\n")
        lines = [ln[:-1] if ln.endswith("\r") else ln for ln in lines]
        closing_ws = None
        if len(lines) > 1 and lines[-1].strip() == "":
            closing_ws = lines[-1]
            lines = lines[:-1]
        common = _raw_common_prefix(lines, closing_ws)
    else:
        common = ""

    for (kind, s, e) in segs:
        if kind == "hole":
            _tokenize_range(text, s, e, offset, append)
            continue
        # text segment
        if multi and common:
            seg = text[s:e]
            starts_at_boundary = (s == content_start) or (s > 0 and text[s - 1] == "\n")
            seg_lines = seg.split("\n")
            out = []
            for idx, ln in enumerate(seg_lines):
                if idx == 0 and not starts_at_boundary:
                    out.append(ln)  # continuation of a line after a hole
                    continue
                if ln.startswith(common):
                    out.append(ln[len(common):])
                else:
                    out.append(ln.lstrip())
            val = "\n".join(out)
        else:
            val = text[s:e]
        if val:
            append(("itext", offset + s, offset + e, val))
    return end_pos


def _tokenize_range(text, start, stop, offset, append):
    """Tokenize text[start:stop] (exclusive) into append. Token positions are
    shifted so they are absolute within `text` (plus the caller's base
    offset): the slice's first character is at `start`, so the tokenizer base
    must be `offset + start`, not `offset`."""
    if stop > len(text):
        stop = len(text)
    if start < 0:
        start = 0
    for tk in tokenize(text[start:stop], offset + start):
        append(tk)


def _decode_plain_string(raw):
    """Decode a plain "..." string literal (raw includes both quotes)."""
    out = []
    j = 1
    n = len(raw) - 1
    while j < n:
        c = raw[j]
        if c == "\\":
            ch, nj = _decode_escape(raw, j)
            out.append(ch if ch is not None else raw[j + 1])
            j = nj
        else:
            out.append(c)
            j += 1
    return "".join(out)


def tokenize(text, offset=0):
    """Tokenize a whole C# source text. Returns the flat token list."""
    toks = []
    append = toks.append
    n = len(text)
    i = 0
    while i < n:
        c = text[i]
        # --- constructs needing manual scanning (checked before the fast regex)
        if c == '"' and text[i:i + 3] == '"""':
            i = _lex_raw_string(text, i, append, offset)
            continue
        if c == "/" and i + 1 < n:
            c2 = text[i + 1]
            if c2 == "/":
                j = text.find("\n", i)
                i = n if j < 0 else j
                continue
            if c2 == "*":
                i = _skip_block_comment(text, i)
                continue
        if c == "@":
            if i + 1 < n and text[i + 1] == '"':
                i = _lex_verbatim_string(text, i, append, offset)
                continue
            if i + 1 < n and (text[i + 1].isalpha() or text[i + 1] == "_" or ord(text[i + 1]) > 127):
                j = i + 1
                while j < n and (text[j].isalnum() or text[j] == "_" or ord(text[j]) > 127):
                    j += 1
                append(("id", offset + i, offset + j, text[i:j]))
                i = j
                continue
        if c == "$":
            # Count the '$' run: N dollars mean holes are delimited by N braces.
            d = i
            while d < n and text[d] == "$":
                d += 1
            if d < n and text[d] == '"':
                qe = d
                while qe < n and text[qe] == '"':
                    qe += 1
                if qe - d >= 3:
                    # raw interpolated string ($""", $$""" ...)
                    i = _lex_raw_interpolated(text, i, d - i, append, offset)
                    continue
                # single-quote interpolated ($" ... or $@" ...)
                i = _lex_interpolated(text, i, append, offset)
                continue
            if d < n and text[d] == "@" and d + 1 < n and text[d + 1] == '"':
                # $@" verbatim-interpolated
                i = _lex_interpolated(text, i, append, offset)
                continue
        if c == "+" and text[i + 1:i + 4] == '"""':
            i = _lex_raw_string(text, i + 1, append, offset)
            continue
        if c == "#":
            # preprocessor directive line: skipped entirely (contents of #if
            # regions are ordinary code and lex normally)
            j = text.find("\n", i)
            i = n if j < 0 else j + 1
            continue
        if c == "'":
            i = _lex_char_literal(text, i)
            continue
        if c.isdigit():
            j = _lex_number(text, i)
            append(("num", offset + i, offset + j, text[i:j]))
            i = j
            continue
        # --- fast regex path
        m = _FAST_TOKEN_RE.match(text, i)
        if m is None:
            append(("punct", offset + i, offset + i + 1, c))
            i += 1
            continue
        g = m.group()
        g0 = g[0]
        if g0 in _WS_CHARS:
            i = m.end()
            continue
        if g0 == '"':
            append(("str", offset + i, offset + m.end(), _decode_plain_string(g)))
            i = m.end()
            continue
        if g0.isalpha() or g0 == "_" or ord(g0) > 127:
            append(("id", offset + i, offset + m.end(), g))
            i = m.end()
            continue
        if g0.isdigit():
            i = m.end()
            continue
        append(("punct", offset + i, offset + m.end(), g))
        i = m.end()
    return toks


# ---------------------------------------------------------------------------
# C# declaration parser
# ---------------------------------------------------------------------------

_MODIFIERS = frozenset({
    "public", "private", "protected", "internal", "static", "readonly",
    "virtual", "override", "abstract", "sealed", "partial", "async", "extern",
    "unsafe", "new", "volatile", "required", "file",
})

_TYPE_KEYWORDS = frozenset({"class", "struct", "interface", "record", "enum"})

# statement keywords that can never start a local-function signature
_REJECT_KEYWORDS = frozenset({
    "if", "while", "for", "foreach", "switch", "using", "lock", "fixed",
    "return", "yield", "throw", "goto", "case", "default", "break", "continue",
    "do", "else", "new", "typeof", "sizeof", "checked", "unchecked", "await",
    "catch", "finally", "this", "base", "null", "true", "false", "var", "when",
    "where", "params", "ref", "out", "in", "is", "as", "operator", "try",
    "stackalloc",
})

_FACT_THEORY_ATTRS = ("Fact", "Theory")


def _attr_is_test(names):
    """names: list of dotted attribute names collected for one declaration."""
    is_fact = is_theory = False
    for an in names:
        last = an[an.rfind(".") + 1:]
        if last.endswith("Attribute"):
            last = last[:-9]
        if last == "Fact":
            is_fact = True
        elif last == "Theory":
            is_theory = True
    return is_fact, is_theory


class _DeclParser:
    def __init__(self, text, toks):
        self.text = text
        self.toks = toks
        self.n = len(toks)
        self.decls = []
        self.has_top_level = False
        self.type_stack = []      # enclosing type names (outermost first)
        self.base_stack = []      # base names of enclosing types
        self.ns = None            # current namespace (dotted or None)

    # -- token helpers -----------------------------------------------------
    def k(self, i):
        return self.toks[i][0]

    def x(self, i):
        t = self.toks[i]
        return t[3] if t[0] == "punct" else t[3]

    def is_id(self, i, text=None):
        t = self.toks[i]
        return t[0] == "id" and (text is None or t[3] == text)

    def is_punct(self, i, *chars):
        t = self.toks[i]
        return t[0] == "punct" and t[3] in chars

    def match_bracket(self, i):
        """i at an opening bracket token; returns index just past the match."""
        t = self.toks[i]
        c = t[3]
        closer = {"(": ")", "[": "]", "{": "}", "<": ">"}[c]
        depth = 0
        while i < self.n:
            tk = self.toks[i]
            if tk[0] == "punct":
                if tk[3] == c:
                    depth += 1
                elif tk[3] == closer:
                    depth -= 1
                    if depth == 0:
                        return i + 1
            i += 1
        return self.n

    def _bracket_open(self, i):
        """i at a closing bracket token; returns the index of the matching
        opener, or None when unbalanced (backward mirror of match_bracket)."""
        c = self.toks[i][3]
        opener = {")": "(", "]": "[", "}": "{"}[c]
        depth = 0
        j = i
        while j >= 0:
            tk = self.toks[j]
            if tk[0] == "punct":
                if tk[3] == c:
                    depth += 1
                elif tk[3] == opener:
                    depth -= 1
                    if depth == 0:
                        return j
            j -= 1
        return None

    def emit(self, raw_name, kind, start, end, is_type=False, base_names=None,
             self_spans=(), is_test=False, test_key=None, test_fqn=None):
        if base_names is None:
            # members inherit the innermost enclosing type's base names
            # (impact-v2 MakeDiffDecl / ParseCs base-name propagation)
            base_names = list(self.base_stack[-1]) if self.base_stack else []
        self.decls.append({
            "raw_name": raw_name,
            "name": clean_name(raw_name),
            "kind": kind,
            "start": start,
            "end": end,
            "is_type": is_type,
            "chain": list(self.type_stack),
            "ns": self.ns,
            "base_names": base_names,
            "self_spans": list(self_spans),
            "is_test": is_test,
            "test_key": test_key,
            "test_fqn": test_fqn,
        })

    # -- attribute lists ----------------------------------------------------
    def consume_attrs(self, i, limit):
        """Consume consecutive attribute lists at i. Returns (next_idx, names,
        span_start or None). Attribute names are dotted strings (target
        specifiers like [return: X] are skipped)."""
        start = i
        names = []
        while i < limit and self.is_punct(i, "["):
            depth = 0
            j = i
            while j < limit:
                tk = self.toks[j]
                if tk[0] == "punct":
                    if tk[3] in "([{":
                        depth += 1
                    elif tk[3] in ")]}":
                        depth -= 1
                        if depth == 0:
                            j += 1
                            break
                j += 1
            # split into comma-separated attribute segments within (i, j)
            segs = []
            seg = []
            depth = 0
            for a in range(i + 1, max(j - 1, i + 1)):
                tk = self.toks[a]
                if tk[0] == "punct":
                    if tk[3] in "([{":
                        depth += 1
                    elif tk[3] in ")]}":
                        depth -= 1
                    elif tk[3] == "," and depth == 0:
                        segs.append(seg)
                        seg = []
                        continue
                seg.append(tk)
            segs.append(seg)
            for s in segs:
                b = 0
                # target specifier: ident ':'
                if len(s) >= 3 and s[0][0] == "id" and s[1][0] == "punct" and s[1][3] == ":":
                    b = 2
                seq = []
                while b < len(s) and s[b][0] == "id":
                    seq.append(s[b][3])
                    b += 1
                    if b + 1 < len(s) and s[b][0] == "punct" and s[b][3] == "." and s[b + 1][0] == "id":
                        b += 1
                        continue
                    break
                if seq:
                    names.append(".".join(seq))
            i = j
        if i == start:
            return start, names, None
        return i, names, start

    # -- file level ---------------------------------------------------------
    def parse_file(self):
        i = 0
        n = self.n
        while i < n:
            tk = self.toks[i]
            if tk[0] != "id":
                if self.is_punct(i, "["):
                    j, names, _ = self.consume_attrs(i, n)
                    # file-level attribute: belongs to a following declaration?
                    if j < n and (self.is_id(j) and self.x(j) in _TYPE_KEYWORDS
                                  or self.is_id(j) and self.x(j) in _MODIFIERS):
                        i = self._parse_decl_head(j, n, attrs_start=i, attr_names=names)
                        continue
                    i = j
                    continue
                i += 1
                continue
            w = tk[3]
            if w == "using" or (w == "global" and i + 1 < n and self.is_id(i + 1, "using")):
                j = i
                while j < n and not self.is_punct(j, ";"):
                    j += 1
                i = j + 1 if j < n else n
                continue
            if w == "namespace":
                i = self._parse_namespace(i, n)
                continue
            if w in _TYPE_KEYWORDS or w in _MODIFIERS or w == "delegate":
                i = self._parse_decl_head(i, n)
                continue
            # any other token at file level => top-level statement
            self.has_top_level = True
            self._scan_statements(i, n)
            return
        return

    def _parse_namespace(self, i, n):
        # i at 'namespace'
        j = i + 1
        parts = []
        while j < n and self.k(j) == "id":
            parts.append(self.toks[j][3])
            j += 1
            if j < n and self.is_punct(j, "."):
                parts.append(".")
                j += 1
        name = "".join(parts)
        if j < n and self.is_punct(j, ";"):
            # file-scoped namespace
            old_ns = self.ns
            self.ns = name
            self._parse_file_body(j + 1, n)
            self.ns = old_ns
            return n
        # block namespace: find matching '}'
        if j < n and self.is_punct(j, "{"):
            end = self.match_bracket(j)  # index past '}'
            old_ns = self.ns
            self.ns = name
            self._parse_file_body(j + 1, end - 1)
            self.ns = old_ns
            return end
        return j + 1 if j < n else n

    def _parse_file_body(self, i, end):
        """Parse declarations inside a namespace body (or file scope)."""
        while i < end:
            tk = self.toks[i]
            # attribute lists must be checked before the non-id skip below:
            # a declaration's span starts at the first '[' of its attributes
            # (Roslyn MemberDeclarationSyntax/TypeDeclarationSyntax spans
            # include the attribute list), so the attributes have to be
            # consumed here or the decl span would start after them.
            if self.is_punct(i, "["):
                j, names, _ = self.consume_attrs(i, end)
                if j < end and self.k(j) == "id" and (self.x(j) in _TYPE_KEYWORDS or self.x(j) in _MODIFIERS or self.x(j) == "delegate"):
                    i = self._parse_decl_head(j, end, attrs_start=i, attr_names=names)
                    continue
                i = j
                continue
            if tk[0] != "id":
                i += 1
                continue
            w = tk[3]
            if w == "using" or (w == "global" and i + 1 < end and self.is_id(i + 1, "using")):
                j = i
                while j < end and not self.is_punct(j, ";"):
                    j += 1
                i = j + 1 if j < end else end
                continue
            if w == "namespace":
                i = self._parse_namespace(i, end)
                continue
            if w in _TYPE_KEYWORDS or w in _MODIFIERS or w == "delegate":
                i = self._parse_decl_head(i, end)
                continue
            i += 1

    # -- declaration heads ---------------------------------------------------
    def _parse_decl_head(self, i, limit, attrs_start=None, attr_names=None):
        """Parse a type/member declaration starting at i (first non-attr token).

        attrs_start/attr_names: pre-consumed attribute list info (file level).
        Returns the index just past the declaration.
        """
        if attrs_start is None:
            j, attr_names, attrs_start = self.consume_attrs(i, limit)
            i = j
        decl_start = i
        # modifiers
        while i < limit and self.k(i) == "id" and self.toks[i][3] in _MODIFIERS:
            i += 1
        if i >= limit:
            return limit
        w = self.toks[i][3] if self.k(i) == "id" else None
        if w == "alias":
            # 'extern alias X;' — ExternAliasDeclarationSyntax, not collected
            return self._skip_decl_body(i, limit)
        if w in _TYPE_KEYWORDS:
            return self._parse_type_decl(i, limit, decl_start, attrs_start)
        if w == "delegate":
            return self._parse_delegate(i, limit, decl_start, attrs_start)
        return self._parse_member(decl_start, limit, attrs_start, attr_names)

    # -- namespaces / types ---------------------------------------------------
    def _parse_type_decl(self, i, limit, first, attrs_start):
        """i at the type keyword (class/struct/interface/record/enum)."""
        start_tok = i
        kw = self.toks[i][3]
        i += 1
        if kw == "record" and i < limit and self.is_id(i, "struct"):
            i += 1
        if i >= limit or self.k(i) != "id":
            return self._skip_to_semi_or_brace(i, limit)
        name = self.toks[i][3]
        name_idx = i
        i += 1
        # generic parameter list
        if i < limit and self.is_punct(i, "<"):
            i = self.match_bracket(i)
        # primary constructor parameter list (class/record)
        if kw in ("class", "record") and i < limit and self.is_punct(i, "("):
            i = self.match_bracket(i)
        # base list
        base_names = []
        if i < limit and self.is_punct(i, ":"):
            i, base_names = self._parse_base_list(i, limit)
        # body or semicolon
        end = self._scan_to_body_end(i, limit)
        span_start = self.toks[attrs_start if attrs_start is not None else first][1]
        # emit BEFORE pushing: the type decl's chain excludes itself
        self.emit(name, "Type", span_start, end, is_type=True, base_names=base_names)
        self.type_stack.append(name)
        self.base_stack.append(base_names)
        # find the body block for member parsing (may follow a where-clause)
        b = i
        while b < limit and not (self.toks[b][0] == "punct" and self.toks[b][3] in "{;"):
            b += 1
        if b < limit and self.toks[b][3] == "{":
            body_end = self.match_bracket(b) - 1
            if kw == "enum":
                self._parse_enum_members(b + 1, body_end)
            else:
                self._parse_type_body(b + 1, body_end)
            self.base_stack.pop()
            self.type_stack.pop()
            return self.match_bracket(b)
        self.base_stack.pop()
        self.type_stack.pop()
        return (b + 1) if b < limit else limit

    def _parse_base_list(self, i, limit):
        """i at ':'. Collect base-list tokens until '{', ';' or 'where';
        return (next_idx, cleaned base names)."""
        j = i + 1
        items = []
        cur = []
        angle = 0
        depth = 0
        while j < limit:
            tk = self.toks[j]
            if tk[0] == "id" and tk[3] == "where" and depth == 0 and angle == 0:
                j += 1
                break
            if tk[0] == "punct":
                c = tk[3]
                if c == "{":
                    if depth == 0 and angle == 0:
                        break  # body start: base list ended
                    depth += 1
                elif c in "([{":
                    depth += 1
                elif c in ")]}":
                    depth -= 1
                    if depth < 0:
                        break
                elif c == "<":
                    angle += 1
                elif c == ">":
                    angle -= 1
                elif depth == 0 and angle == 0:
                    if c in ";}":
                        break
                    if c == ",":
                        items.append(cur)
                        cur = []
                        j += 1
                        continue
            cur.append(tk)
            j += 1
        if cur:
            items.append(cur)
        names = []
        for item in items:
            # rightmost identifier at angle depth 0
            angle = 0
            last_id = None
            for tk in item:
                if tk[0] == "punct":
                    if tk[3] == "<":
                        angle += 1
                    elif tk[3] == ">":
                        angle -= 1
                elif tk[0] == "id" and angle == 0:
                    last_id = tk[3]
            n = clean_name(last_id)
            if n is not None and n not in names:
                names.append(n)
        return j, names

    def _scan_to_body_end(self, i, limit):
        """From i (after base list), find '{...}' body or ';' or '=>...;'.
        Returns the end offset (exclusive, in characters) of the declaration."""
        while i < limit:
            tk = self.toks[i]
            if tk[0] == "punct":
                c = tk[3]
                if c == "{":
                    e = self.match_bracket(i)
                    return self.toks[e - 1][2]
                if c == ";":
                    return tk[2]
                if c == "=>":
                    j = i + 1
                    depth = 0
                    while j < limit:
                        t2 = self.toks[j]
                        if t2[0] == "punct":
                            if t2[3] in "([{":
                                depth += 1
                            elif t2[3] in ")]}":
                                depth -= 1
                            elif t2[3] == ";" and depth == 0:
                                return t2[2]
                        j += 1
                    return self.toks[limit - 1][2] if limit > i else tk[2]
            i += 1
        return self.toks[limit - 1][2] if limit > 0 else 0

    def _parse_type_body(self, i, end):
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct" and tk[3] == "}":
                i += 1
                continue
            nxt = self._parse_member_or_skip(i, end)
            if nxt <= i:
                i += 1
            else:
                i = nxt

    def _parse_member_or_skip(self, i, end):
        # A type body can contain nested type declarations (class/struct/
        # record/enum/interface/delegate), not just members: _parse_decl_head
        # dispatches both.
        try:
            return self._parse_decl_head(i, end)
        except IndexError:
            return end

    # -- members -------------------------------------------------------------
    def _parse_member(self, first, end, attrs_start=None, attr_names=None):
        if attrs_start is None:
            j, attr_names, attrs_start = self.consume_attrs(first, end)
        else:
            j = first
        # modifiers
        while j < end and self.k(j) == "id" and self.toks[j][3] in _MODIFIERS:
            j += 1
        if j >= end:
            return end
        is_event = False
        if self.k(j) == "id" and self.toks[j][3] == "event":
            is_event = True
            j += 1
            while j < end and self.k(j) == "id" and self.toks[j][3] in _MODIFIERS:
                j += 1
        if j >= end:
            return end
        # operator declarations are not collected: 'operator', optionally
        # preceded by the implicit/explicit conversion keyword
        o = j
        while o < end and self.k(o) == "id" and self.toks[o][3] in ("implicit", "explicit"):
            o += 1
        if o < end and self.k(o) == "id" and self.toks[o][3] == "operator":
            return self._skip_decl_body(o, end)
        # fixed-size buffer field: 'fixed' + type + name + '[' size-expr ']'
        if self.k(j) == "id" and self.toks[j][3] == "fixed":
            j += 1
        # walk the head to its terminator
        head = self._find_head_terminator(j, end)
        if head is None:
            return self._skip_decl_body(j, end)
        term_idx, term = head
        if term == "(" and term_idx == j:
            # tuple return/array type: "( T1 a, T2 b ) [suffixes] NAME <term>".
            # A member declaration head cannot otherwise start with '(', so
            # the first depth-0 '(' was the tuple; rescan past it for the
            # real terminator after the member name.
            close = self.match_bracket(term_idx)
            head2 = self._find_head_terminator(close, end)
            if head2 is None:
                return self._skip_decl_body(close, end)
            term_idx, term = head2
        span_start = self.toks[attrs_start if attrs_start is not None else first][1]
        # indexer: type tokens, 'this', '['
        if term_idx > j:
            probe = j
            while probe < term_idx and self.k(probe) == "id":
                if self.toks[probe][3] == "this":
                    break
                probe += 1
            if probe < term_idx and self.is_id(probe, "this") \
                    and probe + 1 < end and self.is_punct(probe + 1, "["):
                return self._parse_indexer(probe, end, span_start)
        name_idx = self._head_name(term_idx)
        if name_idx is None:
            return self._skip_decl_body(term_idx, end)
        raw_name = self.toks[name_idx][3]

        if term == "(":
            close = self.match_bracket(term_idx)
            # ctor vs method: any non-modifier token between head start and name?
            has_type = False
            p = j
            while p < name_idx:
                if self.k(p) == "id" and self.toks[p][3] not in _MODIFIERS:
                    has_type = True
                    break
                p += 1
            if is_event:
                # event with parameters is not valid C#; treat conservatively
                return self._skip_decl_body(close, end)
            if not has_type and not self.type_stack:
                return self._skip_decl_body(close, end)
            if not has_type:
                # constructor: name = enclosing type name (no self-ident exclusion,
                # matching impact-v2 CollectSelfIdentifiers)
                end_off = self._member_body_end(close, end)
                self.emit(self.type_stack[-1] if self.type_stack else ".ctor", "Ctor",
                          span_start, end_off)
                body_range = self._body_range(close, end)
                if body_range is not None:
                    self._scan_statements(body_range[0], body_range[1])
                return self._after_body(end_off, close, end)
            # method: test attribute detection
            is_fact, is_theory = _attr_is_test(attr_names)
            end_off = self._member_body_end(close, end)
            test_key = test_fqn = None
            if is_fact or is_theory:
                class_fqn = self._class_fqn(raw_name)
                test_key = class_fqn + "::" + raw_name
                test_fqn = class_fqn + "." + raw_name
            self.emit(raw_name, "Method", span_start, end_off,
                      self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])],
                      is_test=is_fact or is_theory, test_key=test_key, test_fqn=test_fqn)
            # local functions inside the method body
            body_range = self._body_range(close, end)
            if body_range is not None:
                self._scan_statements(body_range[0], body_range[1])
            return self._after_body(end_off, close, end)

        if term == "{":
            close = self.match_bracket(term_idx)
            if is_event:
                # accessor-block event: Roslyn's EventDeclarationSyntax is not
                # collected by impact-v2; consume the body without emitting.
                return close
            # property with accessor block
            body_end_off = self.toks[close - 1][2]
            # property initializer after '}'?
            q = close
            if q < end and self.is_punct(q, "="):
                semi = self._find_semi(q, end)
                if semi is not None:
                    body_end_off = self.toks[semi][2]
                    q = semi + 1
            self.emit(raw_name, "Property", span_start, body_end_off,
                      self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])])
            # local functions inside accessor bodies
            self._scan_statements(term_idx + 1, close - 1)
            return q

        if term == "=>":
            semi = self._find_semi(term_idx, end)
            end_off = self.toks[semi][2] if semi is not None else self.toks[end - 1][2]
            if is_event:
                self.emit(raw_name, "Event", span_start, end_off,
                          self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])])
            else:
                self.emit(raw_name, "Property", span_start, end_off,
                          self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])])
            return semi + 1 if semi is not None else end

        if term == ";":
            # field (single or part of a multi-variable declaration)
            end_off = self.toks[term_idx][2]
            pairs = self._field_vars(j, term_idx, end)
            if not pairs:
                pairs = [(raw_name, name_idx)]
            for nm, idx in pairs:
                self.emit(nm, "Event" if is_event else "Field", span_start, end_off,
                          self_spans=[(self.toks[idx][1], self.toks[idx][2])])
            return term_idx + 1

        if term in ("=", ","):
            semi = self._find_semi(term_idx, end)
            end_off = self.toks[semi][2] if semi is not None else self.toks[end - 1][2]
            pairs = self._field_vars(j, semi if semi is not None else end, end)
            if not pairs:
                pairs = [(raw_name, name_idx)]
            for nm, idx in pairs:
                self.emit(nm, "Event" if is_event else "Field", span_start, end_off,
                          self_spans=[(self.toks[idx][1], self.toks[idx][2])])
            return (semi + 1) if semi is not None else end

        return self._skip_decl_body(term_idx, end)

    # -- member helpers ------------------------------------------------------
    def _find_head_terminator(self, j, end):
        """Walk from j to the first depth-0 terminator among ( { => ; = ,.

        Returns (token_index, terminator_text) or None.
        """
        depth = 0
        angle = 0
        i = j
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                c = tk[3]
                if c == "(":
                    if depth == 0 and angle == 0:
                        return (i, "(")
                    depth += 1
                elif c == "[":
                    depth += 1
                elif c == "{":
                    if depth == 0 and angle == 0:
                        return (i, "{")
                    depth += 1
                elif c == "}" or c == "]" or c == ")":
                    depth -= 1
                    if depth < 0:
                        return None
                elif c == "<":
                    angle += 1
                elif c == ">":
                    angle -= 1
                elif depth == 0 and angle == 0:
                    if c == "=>":
                        return (i, "=>")
                    if c == ";":
                        return (i, ";")
                    if c == "=":
                        return (i, "=")
                    if c == ",":
                        return (i, ",")
            elif tk[0] == "id":
                if tk[3] in _REJECT_KEYWORDS and depth == 0 and angle == 0 and i == j:
                    return None
            elif tk[0] == "str":
                # string where a signature is expected: not a declaration head
                return None
            i += 1
        return None

    def _head_name(self, term_idx):
        """Identifier that names the member before the terminator."""
        j = term_idx - 1
        if j < 0:
            return None
        # fixed-size buffer field: name [size-expression] <terminator>
        if self.is_punct(j, "]"):
            lb = self._bracket_open(j)
            if lb is None or lb - 1 < 0:
                return None
            j = lb - 1
        # skip one trailing generic argument list: Name<T>( / Name<T> {
        if self.is_punct(j, ">"):
            depth = 0
            while j >= 0:
                if self.is_punct(j, ">"):
                    depth += 1
                elif self.is_punct(j, "<"):
                    depth -= 1
                    if depth == 0:
                        j -= 1
                        break
                j -= 1
            if j < 0:
                return None
        if self.k(j) == "id":
            return j
        return None

    def _member_body_end(self, close_idx, end):
        """After a ')' parameter list: find '{' body, ';' or '=> ...;'."""
        i = close_idx
        depth = 0
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                c = tk[3]
                if c == "{" and depth == 0:
                    e = self.match_bracket(i)
                    return self.toks[e - 1][2]
                if c in "([{":
                    depth += 1
                elif c in ")]}":
                    depth -= 1
                elif depth == 0:
                    if c == ";":
                        return tk[2]
                    if c == "=>":
                        semi = self._find_semi(i, end)
                        return self.toks[semi][2] if semi is not None else tk[2]
            i += 1
        return self.toks[end - 1][2] if end > 0 else 0

    def _body_range(self, close_idx, end):
        """Token index range (start, end) of the '{...}' block body after
        close_idx, or None when the declaration has no block body.

        Expression-bodied members (``=> expr;``) and abstract/interface members
        (``;``) have no statement block: returning None keeps callers from
        scanning a LATER declaration's block as if it were this one's body.
        """
        i = close_idx
        depth = 0
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                c = tk[3]
                if c == "{" and depth == 0:
                    e = self.match_bracket(i)
                    return (i + 1, e - 1)
                if c in "([{":
                    depth += 1
                elif c in ")]}":
                    depth -= 1
                elif depth == 0 and (c == "=>" or c == ";"):
                    return None
            i += 1
        return None

    def _after_body(self, end_off, close_idx, end):
        # find the token index just past the declaration body for the caller
        i = close_idx
        depth = 0
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                if tk[3] in "([{":
                    depth += 1
                elif tk[3] in ")]}":
                    depth -= 1
                    if depth == 0:
                        return i + 1
                elif tk[3] == ";" and depth == 0:
                    return i + 1
                elif tk[3] == "=>" and depth == 0:
                    semi = self._find_semi(i, end)
                    return (semi + 1) if semi is not None else end
            i += 1
        return end

    def _find_semi(self, i, end):
        depth = 0
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                c = tk[3]
                if c in "([{":
                    depth += 1
                elif c in ")]}":
                    depth -= 1
                elif c == ";" and depth == 0:
                    return i
            i += 1
        return None

    def _skip_decl_body(self, i, end):
        """Skip an uncollected declaration (operator, malformed, ...)."""
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                if tk[3] == "{":
                    return self.match_bracket(i)
                if tk[3] == ";":
                    return i + 1
            i += 1
        return end

    def _parse_indexer(self, this_idx, end, span_start):
        i = this_idx + 1  # at '['
        if self.is_punct(i, "["):
            i = self.match_bracket(i)
        # find body/semicolon
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct":
                if tk[3] == "{":
                    e = self.match_bracket(i)
                    self.emit("Item", "Indexer", span_start, self.toks[e - 1][2])
                    return e
                if tk[3] == ";":
                    self.emit("Item", "Indexer", span_start, tk[2])
                    return i + 1
                if tk[3] == "=>":
                    semi = self._find_semi(i, end)
                    off = self.toks[semi][2] if semi is not None else tk[2]
                    self.emit("Item", "Indexer", span_start, off)
                    return (semi + 1) if semi is not None else end
            i += 1
        return end

    def _field_vars(self, j, stop, end):
        """(name, token_index) pairs for the variables of a field declaration.

        Parses the declarator list ``[Type] v1 [= expr1] , v2 [= expr2] ;``.
        A variable identifier is a depth-0 id OUTSIDE any initializer that is
        followed by '=', ',' or ';' (the terminating token may sit exactly at
        index `stop`). Identifiers inside an initializer expression (between a
        '=' and the next depth-0 ',') are expression operands, not variables —
        e.g. the ``F`` in ``bool x = cfg.Value.F;`` must not be collected.
        """
        out = []
        depth = 0
        angle = 0
        in_initializer = False
        i = j
        while i < stop:
            tk = self.toks[i]
            if tk[0] == "punct":
                c = tk[3]
                if c in "([{":
                    depth += 1
                elif c in ")]}":
                    depth -= 1
                elif c == "<":
                    angle += 1
                elif c == ">":
                    angle -= 1
                elif c == "," and depth == 0 and angle == 0 and in_initializer:
                    # declarator separator: the initializer just ended
                    in_initializer = False
            elif tk[0] == "id" and depth == 0 and angle == 0 and not in_initializer:
                nx = i + 1
                if nx < end and self.is_punct(nx, "=", ",", ";"):
                    out.append((tk[3], i))
                    if self.is_punct(nx, "="):
                        in_initializer = True
            i += 1
        return out

    def _class_fqn(self, method_name):
        ns = self.ns
        chain = list(self.type_stack)
        class_part = ".".join(chain)
        if ns:
            class_part = ns + "." + class_part
        return class_part

    def _skip_to_semi_or_brace(self, i, limit):
        return self._skip_decl_body(i, limit)

    def _parse_delegate(self, i, limit, first, attrs_start):
        """delegate RetType Name(params);  (i at 'delegate')."""
        i += 1  # past 'delegate'
        head = self._find_head_terminator(i, limit)
        span_start = self.toks[attrs_start if attrs_start is not None else first][1]
        if head is None:
            return self._skip_decl_body(i, limit)
        term_idx, term = head
        name_idx = self._head_name(term_idx)
        if name_idx is None or term != "(":
            return self._skip_decl_body(term_idx, limit)
        semi = self._find_semi(term_idx, limit)
        end_off = self.toks[semi][2] if semi is not None else self.toks[limit - 1][2]
        self.emit(self.toks[name_idx][3], "Delegate", span_start, end_off,
                  self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])])
        return (semi + 1) if semi is not None else limit

    def _parse_enum_members(self, i, end):
        """Parse enum member declarations inside [i, end)."""
        while i < end:
            tk = self.toks[i]
            if tk[0] == "punct" and tk[3] == "}":
                break
            j, attr_names, attrs_start = self.consume_attrs(i, end)
            if j >= end:
                break
            if self.k(j) != "id":
                i = j + 1 if j > i else i + 1
                continue
            name_idx = j
            j += 1
            member_end_idx = name_idx
            # optional '= value' up to depth-0 ',' or '}'
            k = j
            depth = 0
            while k < end:
                tk2 = self.toks[k]
                if tk2[0] == "punct":
                    if tk2[3] in "([{":
                        depth += 1
                    elif tk2[3] in ")]}":
                        depth -= 1
                    elif depth == 0 and tk2[3] in ",}":
                        break
                    elif tk2[3] == "=" and depth == 0:
                        pass
                k += 1
            # member span ends at the last token before the ',' or '}'
            last = k - 1
            while last > name_idx and self.toks[last][0] == "punct" and self.toks[last][3] in ",":
                last -= 1
            end_off = self.toks[last][2] if last >= name_idx else self.toks[name_idx][2]
            start_off = self.toks[attrs_start][1] if attrs_start is not None else self.toks[name_idx][1]
            self.emit(self.toks[name_idx][3], "EnumMember", start_off, end_off,
                      self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])])
            # advance past the ',' (if any)
            i = k if k < end else end
            if i < end and self.is_punct(i, ","):
                i += 1

    # -- local functions / top-level statements -------------------------------
    def _scan_statements(self, start, end):
        """Scan [start, end) for local functions at statement-start positions."""
        at_stmt_start = True
        i = start
        while i < end:
            if at_stmt_start:
                r = self._try_local_func(i, end)
                if r is not None:
                    i = r
                    # _after_body stops just past the function's '}'/';', so r
                    # is itself a statement boundary: keep the flag set so a
                    # following local function is tried too (otherwise every
                    # other local function in a run was silently dropped).
                    at_stmt_start = True
                    continue
            tk = self.toks[i]
            at_stmt_start = tk[0] == "punct" and tk[3] in (";", "}", "{")
            i += 1

    def _try_local_func(self, i, end):
        """Try to parse a local function at statement position i.

        Returns the next token index past the declaration, or None.
        """
        j = i
        attrs_start = None
        if self.is_punct(j, "["):
            j, _names, attrs_start = self.consume_attrs(j, end)
        while j < end and self.k(j) == "id" and self.toks[j][3] in _MODIFIERS:
            j += 1
        if j >= end:
            return None
        # walk to the first depth-0 '('
        depth = 0
        angle = 0
        k = j
        tuple_skipped = False
        while k < end:
            tk = self.toks[k]
            if tk[0] == "punct":
                c = tk[3]
                if c == "(":
                    if depth == 0:
                        name_idx = self._head_name(k)
                        if name_idx is not None:
                            # require at least one non-modifier type token before the name
                            has_type = False
                            p = j
                            while p < name_idx:
                                if self.k(p) == "id" and self.toks[p][3] not in _MODIFIERS:
                                    has_type = True
                                    break
                                p += 1
                            if not has_type:
                                return None
                            close = self.match_bracket(k)
                            # A real local function's ')' is followed by '{' or
                            # '=>' (possibly after a 'where' constraint clause);
                            # a ternary true-branch call is followed by ':'.
                            if close >= end:
                                return None
                            _bt = self.toks[close]
                            if not ((_bt[0] == "punct" and _bt[3] in ("{", "=>"))
                                    or (_bt[0] == "id" and _bt[3] == "where")):
                                return None
                            end_off = self._member_body_end(close, end)
                            span_start = self.toks[attrs_start][1] if attrs_start is not None else self.toks[i][1]
                            self.emit(self.toks[name_idx][3], "LocalFunction", span_start, end_off,
                                      self_spans=[(self.toks[name_idx][1], self.toks[name_idx][2])])
                            body = self._body_range(close, end)
                            if body is not None:
                                self._scan_statements(body[0], body[1])
                            return self._after_body(end_off, close, end)
                        # no name before '(' -> parenthesized expr / tuple type: skip and continue
                        k = self.match_bracket(k)
                        tuple_skipped = True
                        continue
                    depth += 1
                elif c == "[":
                    depth += 1
                elif c == "{":
                    return None
                elif c in ")]}":
                    depth -= 1
                    if depth < 0:
                        return None
                elif c == "<":
                    angle += 1
                elif c == ">":
                    angle -= 1
                elif depth == 0 and c == "=>":
                    # A local-function signature cannot contain '=>' before the
                    # name's parameter list; this is an expression-bodied accessor
                    # (get =>/set =>) or expression statement leaking into the scan.
                    return None
                elif depth == 0 and c in ";=,.:":
                    return None
                elif depth == 0 and c in "+-*/%&|^!~":
                    # '?' is NOT rejected here: nullable type suffixes
                    # ('Chapter? M(', 'OriginalArchiveIndex? M(') are legal
                    # signature heads. A ternary 'e ? f() : g' is filtered by
                    # the body check below (a local function's ')' is followed
                    # by '{' or '=>', a ternary's true-branch call by ':').
                    return None
            elif tk[0] == "id":
                if tk[3] in _REJECT_KEYWORDS and depth == 0 and k == j:
                    return None
            else:
                return None
            k += 1
        return None


# ---------------------------------------------------------------------------
# refs/strings computation and file-entry assembly
# ---------------------------------------------------------------------------

def _collect_refs_strings(text, toks, decls):
    """Fill refs/strings for each decl by sweeping the token stream.

    Mirrors Roslyn's per-declaration DescendantTokens: a token contributes to
    every declaration whose span encloses it (nesting forest). Self-identifier
    spans are excluded file-globally, exactly like impact-v2's selfIdents set.
    """
    if not decls:
        return
    excluded = set()
    for d in decls:
        for s in d["self_spans"]:
            excluded.add(s)
    # attribute-target specifiers are keyword tokens in Roslyn, not refs
    for idx in range(1, len(toks) - 1):
        tk = toks[idx]
        if tk[0] == "id" and tk[3] in _CS_ATTR_TARGETS:
            prev, nxt = toks[idx - 1], toks[idx + 1]
            if (prev[0] == "punct" and prev[3] == "["
                    and nxt[0] == "punct" and nxt[3] == ":"):
                excluded.add((tk[1], tk[2]))
    for d in decls:
        d["refs"] = set()
        d["strings"] = set()
    order = sorted(range(len(decls)), key=lambda idx: (decls[idx]["start"], -decls[idx]["end"]))
    stack = []
    oi = 0
    n = len(decls)
    for tk in toks:
        tk_start = tk[1]
        while stack and decls[stack[-1]]["end"] <= tk_start:
            stack.pop()
        while oi < len(order) and decls[order[oi]]["start"] <= tk_start:
            d = decls[order[oi]]
            if d["end"] > tk_start:
                stack.append(order[oi])
            oi += 1
        if not stack:
            continue
        if tk[0] == "id":
            if (tk[1], tk[2]) in excluded:
                continue
            if tk[3] in _CS_LEXER_KEYWORDS:
                continue
            c = clean_name(tk[3])
            if c is not None:
                for di in stack:
                    decls[di]["refs"].add(c)
        elif tk[0] == "str":
            # Roslyn does not collect u8-suffixed literals ("..."u8 is a
            # Span<byte> literal, not a StringLiteralExpression value); the
            # lightweight lexer sees the plain "..." part, so skip the
            # suffix case to match the oracle's strings.
            if text[tk[2]:tk[2] + 2] == "u8":
                continue
            v = tk[3]
            if len(v) >= 3:
                for di in stack:
                    decls[di]["strings"].add(v)
        elif tk[0] == "itext":
            v = tk[3]
            if len(v) >= 3:
                for di in stack:
                    decls[di]["strings"].add(v)


class CsParseError(Exception):
    """Raised when the lightweight C# lexer/parser cannot make sense of a
    source file. Callers must treat it as "declarations unknown" and widen
    the prediction conservatively — never as an empty parse result, which
    would silently under-select."""


def parse_cs_source(text):
    """Parse C# source text into (decls, has_top_level, has_test_methods).

    Raises CsParseError when parsing fails, so callers can widen instead of
    mistaking a parse failure for a declaration-free file.
    """
    try:
        toks = tokenize(text)
        p = _DeclParser(text, toks)
        p.parse_file()
        decls = p.decls
        _collect_refs_strings(text, toks, decls)
    except Exception as e:
        raise CsParseError(str(e) or type(e).__name__) from e
    has_test = any(d["is_test"] for d in decls)
    return decls, p.has_top_level, has_test


def parse_razor(rel, src):
    """Port of Inventory.ParseRazor: component name = file stem; refs = all
    word tokens; strings = quoted contents len>=3."""
    comp = os.path.basename(rel)
    for ext in (".razor", ".cshtml"):
        if comp.endswith(ext):
            comp = comp[:-len(ext)]
            break
    refs = set()
    for m in re.finditer(r"[A-Za-z_][A-Za-z0-9_]*", src):
        c = clean_name(m.group())
        if c is not None:
            refs.add(c)
    strs = set()
    for m in re.finditer(r'"([^"\r\n]{3,})"', src):
        v = m.group(1)
        if len(v) >= 3:
            strs.add(v)
    d = {
        "raw_name": comp,
        "name": comp,  # impact-v2 interns the raw stem (no cleaning)
        "kind": "RazorComponent",
        "start": 0,
        "end": len(src),
        "is_type": True,
        "chain": [],
        "ns": None,
        "base_names": [],
        "self_spans": [],
        "is_test": False,
        "test_key": None,
        "test_fqn": None,
        "refs": refs,
        "strings": strs,
    }
    return {
        "path": rel,
        "project": "",
        "kind": "razor",
        "decls": [d],
        "has_test_methods": False,
        "component_name": comp,
        "resx_keys": [],
    }


_RESX_KEY_RE = re.compile(r'<data\s+name="([^"]+)"')
_CULTURE_STEM_RE = re.compile(r"^(.+)\.([a-zA-Z]{2,3}(?:-[a-zA-Z]{2,3})*)$")


def parse_resx(rel, src):
    """Port of Inventory.ParseResx: <data name=...> keys; component stem with
    culture suffix stripped (greedy stem, same regex semantics as .NET)."""
    keys = [m.group(1) for m in _RESX_KEY_RE.finditer(src)]
    stem = os.path.basename(rel)
    if stem.endswith(".resx"):
        stem = stem[:-len(".resx")]
    cm = _CULTURE_STEM_RE.match(stem)
    comp = cm.group(1) if cm else stem
    return {
        "path": rel,
        "project": "",
        "kind": "resx",
        "decls": [],
        "has_test_methods": False,
        "component_name": comp,
        "resx_keys": keys,
    }


# ---------------------------------------------------------------------------
# inventory
# ---------------------------------------------------------------------------

class Inventory:
    def __init__(self):
        self.files = {}            # rel -> FileEntry dict (insertion ordered)
        self.decls = []            # flat; index == id
        self.index = {}            # name -> [decl ids]
        self.declared_names = set()
        self.boot_sensitive = []   # [(project, test_key)]
        self.scanner_tests = {}    # project -> [test keys]
        self.totals = {}           # test project -> set(test_key)
        self.build_ms = 0
        self.total_methods = 0


def _excluded(rel):
    return ("obj/" in rel or "bin/" in rel or rel.startswith("native/")
            or "test_data/" in rel or "TestResults/" in rel or rel.startswith(".git/"))


def _read_text(path):
    """File.ReadAllText equivalent: UTF-8 with BOM stripped."""
    with open(path, "rb") as fh:
        data = fh.read()
    if data.startswith(b"\xef\xbb\xbf"):
        data = data[3:]
    return data.decode("utf-8", errors="replace")


_SCAN_REGEX = re.compile(r"\.GetTypes\(\)|Activator\.CreateInstance|Assembly\.Load|Type\.GetType\(")
_BOOT_MARKERS = frozenset({"WebApplicationFactory", "WebHostBuilder", "CreateHostBuilder"})


def _parse_cs_file(args):
    repo, rel = args
    try:
        src = _read_text(os.path.join(repo, rel))
    except OSError:
        return rel, None
    try:
        decls, has_top, has_test = parse_cs_source(src)
        parse_error = False
    except CsParseError:
        # Record the failure so analyze_commit can widen instead of treating
        # the file as declaration-free.
        decls, has_top, has_test, parse_error = [], False, False, True
    return rel, {
        "path": rel, "project": "", "kind": "cs",
        "decls": decls, "has_test_methods": has_test,
        "component_name": None, "resx_keys": [],
        "parse_error": parse_error,
    }


def build_inventory(repo, project_of, workers=0):
    """Build the inventory from the repo working tree (port of Inventory.Build)."""
    t0 = time.monotonic()
    cs_files = []
    razor_files = []
    resx_files = []
    for dirpath, dirnames, filenames in os.walk(repo):
        dirnames.sort()
        for fn in filenames:
            rel = os.path.relpath(os.path.join(dirpath, fn), repo).replace(os.sep, "/")
            if _excluded(rel):
                continue
            if fn.endswith(".cs"):
                cs_files.append(rel)
            elif fn.endswith(".razor"):
                razor_files.append(rel)
            elif fn.endswith(".resx"):
                resx_files.append(rel)
    cs_files.sort()
    razor_files.sort()
    resx_files.sort()

    files = {}
    parsed_cs = {}
    if workers > 1 and len(cs_files) > 64:
        import multiprocessing
        chunk = (len(cs_files) + workers * 4 - 1) // (workers * 4)
        chunks = [cs_files[i:i + chunk] for i in range(0, len(cs_files), chunk)]
        tasks = [(repo, rel) for c in chunks for rel in c]
        with multiprocessing.Pool(workers) as pool:
            for rel, entry in pool.imap_unordered(_parse_cs_file, tasks, chunksize=8):
                if entry is not None:
                    parsed_cs[rel] = entry
    else:
        for rel in cs_files:
            _, entry = _parse_cs_file((repo, rel))
            if entry is not None:
                parsed_cs[rel] = entry

    for rel in cs_files:
        e = parsed_cs.get(rel)
        if e is not None:
            files[rel] = e
    for rel in razor_files:
        try:
            files[rel] = parse_razor(rel, _read_text(os.path.join(repo, rel)))
        except OSError:
            pass
    for rel in resx_files:
        try:
            files[rel] = parse_resx(rel, _read_text(os.path.join(repo, rel)))
        except OSError:
            pass

    inv = Inventory()
    inv.files = files
    decls = inv.decls
    index = inv.index
    declared = inv.declared_names
    for rel in cs_files + razor_files + resx_files:
        entry = files.get(rel)
        if entry is None:
            continue
        entry["project"] = project_of(rel)
        for d in entry["decls"]:
            d["id"] = len(decls)
            d["file_key"] = rel
            d["project"] = entry["project"]
            decls.append(d)
            if d["name"] is not None:
                declared.add(d["name"])
            if d["is_test"]:
                inv.total_methods += 1
        if entry["component_name"] is not None:
            declared.add(entry["component_name"])
        for k in entry["resx_keys"]:
            n = clean_name(k)
            if n is not None:
                declared.add(n)

    for d in decls:
        for n in d["refs"]:
            index.setdefault(n, []).append(d["id"])
        for n in d["strings"]:
            index.setdefault(n, []).append(d["id"])

    # boot-sensitive tests: test files whose declarations reference host-boot markers
    for entry in files.values():
        if not entry["has_test_methods"]:
            continue
        if not any(r in _BOOT_MARKERS for d in entry["decls"] for r in d["refs"]):
            continue
        for d in entry["decls"]:
            if d["is_test"] and d["test_key"] is not None:
                inv.boot_sensitive.append((entry["project"], d["test_key"]))

    # scanner tests: test-project files containing assembly-scan patterns
    for rel in cs_files:
        entry = files.get(rel)
        if entry is None or entry["project"] not in TEST_PROJECT_SET:
            continue
        try:
            src = _read_text(os.path.join(repo, rel))
        except OSError:
            continue
        if not _SCAN_REGEX.search(src):
            continue
        keys = inv.scanner_tests.setdefault(entry["project"], [])
        for d in entry["decls"]:
            if d["is_test"] and d["test_key"] is not None:
                keys.append(d["test_key"])

    # per-project totals
    inv.totals = {p: set() for p in TEST_PROJECTS}
    for d in decls:
        if d["is_test"] and d["test_key"] is not None:
            s = inv.totals.get(d["project"])
            if s is not None:
                s.add(d["test_key"])

    inv.build_ms = int((time.monotonic() - t0) * 1000)
    return inv


# ---------------------------------------------------------------------------
# diff parser (port of DiffParser.cs)
# ---------------------------------------------------------------------------

_HUNK_HEADER_RE = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")
_DIFF_GIT_RE = re.compile(r"^diff --git a/(.*) b/(.*)$")
_USING_RE = re.compile(r"^(global\s+)?using\s+[\w.]+\s*(=|;)")
_NAMESPACE_RE = re.compile(r"^namespace\s+[\w.]+\s*;")


class Hunk:
    __slots__ = ("old_start", "old_len", "new_start", "new_len", "added", "removed")

    def __init__(self, old_start, old_len, new_start, new_len, added, removed):
        self.old_start = old_start
        self.old_len = old_len
        self.new_start = new_start
        self.new_len = new_len
        self.added = added
        self.removed = removed


class ChangedFile:
    __slots__ = ("path", "status", "old_path", "hunks")

    def __init__(self, path, status, old_path, hunks):
        self.path = path
        self.status = status
        self.old_path = old_path
        self.hunks = hunks

    def is_comment_or_whitespace_only(self):
        for h in self.hunks:
            for l in h.added + h.removed:
                t = l.lstrip("\ufeff").lstrip()
                if len(t) == 0:
                    continue
                if t.startswith("//") or t.startswith("*") or t.startswith("/*") or t.startswith("*/"):
                    continue
                return False
        return True

    def has_preprocessor_change(self):
        for h in self.hunks:
            for l in h.added + h.removed:
                t = l.lstrip("\ufeff").lstrip()
                if not t.startswith("#"):
                    continue
                if t.startswith("#region") or t.startswith("#endregion"):
                    continue
                return True, t
        return False, ""

    @staticmethod
    def _is_binding_header_line(l):
        t = l.lstrip("\ufeff+-").lstrip()
        if len(t) == 0:
            return True
        return bool(_USING_RE.match(t)) or bool(_NAMESPACE_RE.match(t))

    def is_using_only_hunk(self, h):
        return all(self._is_binding_header_line(l) for l in h.added + h.removed)

    @staticmethod
    def is_comment_or_blank_hunk(h):
        for l in h.added + h.removed:
            t = l.lstrip("\ufeff").lstrip()
            if len(t) == 0:
                continue
            if t.startswith("//") or t.startswith("*") or t.startswith("/*") or t.startswith("*/"):
                continue
            return False
        return True

    def old_ranges(self):
        for h in self.hunks:
            if h.old_len > 0:
                yield (h.old_start, h.old_len)


def parse_diff(diff_text):
    """Port of DiffParser.Parse."""
    files = []
    cur = None
    cur_hunk = None
    rename_to = None
    rename_from = None
    added = False
    deleted = False

    def flush_hunk():
        nonlocal cur_hunk
        if cur is not None and cur_hunk is not None:
            cur.hunks.append(cur_hunk)
        cur_hunk = None

    def flush_file():
        nonlocal cur, added, deleted, rename_to, rename_from
        flush_hunk()
        if cur is None:
            return
        status = "A" if added else "D" if deleted else "R" if rename_to is not None else "M"
        files.append(ChangedFile(cur.path, status, rename_from, cur.hunks))
        cur = None
        added = deleted = False
        rename_to = rename_from = None

    for raw in diff_text.split("\n"):
        line = raw.rstrip("\r") if raw.endswith("\r") else raw
        if line.startswith("\ufeffdiff --git "):
            line = line[1:]  # leading BOM on the header line; content lines keep theirs
        if line.startswith("diff --git "):
            flush_file()
            m = _DIFF_GIT_RE.match(line)
            path = m.group(2) if m else line
            cur = ChangedFile(path, "M", None, [])
            continue
        if cur is None:
            continue
        if line.startswith("new file mode"):
            added = True
            continue
        if line.startswith("deleted file mode"):
            deleted = True
            continue
        if line.startswith("rename from "):
            rename_from = line[len("rename from "):].strip()
            cur.old_path = rename_from
            continue
        if line.startswith("rename to "):
            rename_to = line[len("rename to "):].strip()
            cur.path = rename_to
            continue
        if (line.startswith("old mode") or line.startswith("new mode")
                or line.startswith("similarity ") or line.startswith("index ")
                or line.startswith("--- ") or line.startswith("+++ ")):
            continue
        hm = _HUNK_HEADER_RE.match(line)
        if hm:
            flush_hunk()
            cur_hunk = Hunk(int(hm.group(1)), int(hm.group(2)) if hm.group(2) else 1,
                            int(hm.group(3)), int(hm.group(4)) if hm.group(4) else 1,
                            [], [])
            continue
        if cur_hunk is None:
            continue
        if line.startswith("+"):
            cur_hunk.added.append(line[1:])
        elif line.startswith("-"):
            cur_hunk.removed.append(line[1:])
    flush_file()
    return files


# ---------------------------------------------------------------------------
# analysis (port of Program.cs AnalyzeCommit)
# ---------------------------------------------------------------------------

# declaration kinds that participate in diff hunk mapping
# (CollectDeclsForDiff: types, methods, ctors, properties, fields, local
# functions, enum members; delegates/indexers/events are excluded)
_DIFF_KINDS = frozenset({"Type", "Method", "Ctor", "Property", "Field",
                         "LocalFunction", "EnumMember"})

_WORD_RE = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")
_RAZOR_QUOTE_RE = re.compile(r'"([^"\r\n]{3,})"')
_CS_LINE_STRING_RE = re.compile(r'"((?:[^"\\\r\n]|\\.)*)"')
_DI_RE = re.compile(r"Add(?:Scoped|Singleton|Transient|TryAdd(?:Scoped|Singleton|Transient))<([A-Za-z0-9_\.]+)")
_DYNAMIC_RE = re.compile(
    r'Activator\.CreateInstance|\.GetMethod\(\s*"|\.GetProperty\(\s*"|\.GetField\(\s*"'
    r'|\.GetConstructor\(|\.GetTypes\(\)|Type\.GetType\(\s*"|Enum\.Parse\(|Assembly\.Load')

_EXACT_SKIP = frozenset({
    "launchSettings.json", "renovate.json", "LICENSE.txt", "AGENTS.md",
    "check_resx.py", "MangaIngestWithUpscaling.sln.DotSettings.user",
})


def run_git(repo, args):
    """Returns (returncode, stdout decoded)."""
    p = subprocess.run(["git", "-C", repo] + args, capture_output=True)
    return p.returncode, p.stdout.decode("utf-8", errors="replace")


def git_show_or_null(repo, rev, rel):
    """C# RunGitOrNull semantics: exit 0 AND non-empty output, else None."""
    rc, out = run_git(repo, ["show", "%s:%s" % (rev, rel)])
    if rc == 0 and out != "":
        return out
    return None


def read_worktree_file(repo, rel):
    try:
        return _read_text(os.path.join(repo, rel))
    except OSError:
        return None


def line_spans(text):
    """Roslyn SourceText.Lines equivalent: list of (start, end) per line.

    The span of a line excludes its terminator; a text ending in a newline
    yields a final empty line. Verified against Roslyn:
      'a\\nb\\n' -> [(0,1),(2,3),(4,4)]   'a\\nb' -> [(0,1),(2,3)]
    """
    n = len(text)
    spans = []
    i = 0
    s = 0
    last_term_end = -1
    while i < n:
        c = text[i]
        if c == "\r":
            term = 2 if (i + 1 < n and text[i + 1] == "\n") else 1
            spans.append((s, i))
            last_term_end = i + term
            i += term
            s = i
        elif c == "\n":
            spans.append((s, i))
            last_term_end = i + 1
            i += 1
            s = i
        else:
            i += 1
    if n == 0 or (spans and last_term_end == n):
        spans.append((s, s))
    return spans


def hunk_span(lines, start, length):
    """TextSpan of hunk lines [start, start+length) (1-based), or None."""
    li = start - 1
    if li >= len(lines):
        return None
    last = min(start + length - 2, len(lines) - 1)
    return (lines[li][0], lines[last][1])


def smallest_enclosing(decls, span):
    """Impact-v2 SmallestEnclosing: smallest decl whose span covers span."""
    best = None
    s, e = span
    best_len = None
    for d in decls:
        if d["start"] <= s and d["end"] >= e:
            ln = d["end"] - d["start"]
            if best is None or ln < best_len:
                best = d
                best_len = ln
    return best


def analyze_commit(repo, inv, base_rev, head_rev, merge_base, project_of,
                   max_index, max_depth):
    """Port of AnalyzeCommit. Returns a result dict (no JSON framing)."""
    rc, diff_text = run_git(repo, ["diff", "-U0", "--no-renames",
                                   "%s...%s" % (base_rev, head_rev)])
    if rc != 0:
        raise RuntimeError("git diff failed (exit %d)" % rc)
    files = parse_diff(diff_text)

    seeds = set()
    broad_projects = set()
    boot_select = []
    global_all = False
    triggers = []
    # Per-project SELECTION set. It must exist before the file loop: the
    # changed-test-file policy adds that file's HEAD test methods directly to
    # it. inv.totals is only the all-methods denominator — adding there would
    # be a silent no-op (the key is already in it).
    selected = {p: set() for p in TEST_PROJECTS}

    def broad(proj, reason):
        nonlocal global_all
        if proj != "" and proj in AFFECTED_BY_PROJECT:
            for x in AFFECTED_BY_PROJECT[proj]:
                broad_projects.add(x)
        else:
            global_all = True
        triggers.append(reason)

    def seed(n):
        c = clean_name(n)
        if c is not None:
            seeds.add(c)

    def seed_all_decls_in(fe):
        if fe is None:
            return
        for d in fe["decls"]:
            seed(d["name"])
            for tn in d["chain"]:
                seed(tn)

    def seed_line_text(line, is_razor):
        text = line[1:] if (line.startswith("+") or line.startswith("-")) else line
        for m in _WORD_RE.finditer(text):
            c = clean_name(m.group())
            if c is not None and c in inv.declared_names:
                seeds.add(c)
        if is_razor:
            for m in _RAZOR_QUOTE_RE.finditer(text):
                v = m.group(1)
                if len(v) >= 3:
                    seeds.add(v)
        else:
            # string literals on changed lines (routes / keys / log messages
            # asserted by tests); raw content, escapes NOT decoded (C# parity)
            for m in _CS_LINE_STRING_RE.finditer(text):
                v = m.group(1)
                if len(v) >= 3:
                    seeds.add(v)

    for f in files:
        rel = f.path.replace("\\", "/")
        proj = project_of(rel)
        fn = os.path.basename(rel)

        # Architecture/structural guard tests reference production files by
        # their repo-relative path string: seed the path itself.
        seed(rel)

        # ---- generated / non-source artifacts ----
        if (rel.startswith("docs/") or rel.startswith(".github/") or rel.startswith("scripts/")
                or rel.startswith("TestResults/")
                or rel.endswith(".md") or rel.endswith(".yml") or rel.endswith(".yaml")
                or rel.endswith(".sh") or rel.endswith(".ps1")
                or rel.startswith("docker") or rel.endswith("Dockerfile")
                or rel.endswith(".runsettings") or rel in _EXACT_SKIP):
            continue

        # ---- policy: global all ----
        if (rel.startswith("test_data/") or rel.startswith("native/")
                or rel.endswith(".proto") or rel == "global.json"
                or rel.startswith("Directory.Build") or rel.endswith(".sln")
                or rel.endswith(".slnx") or rel == ".editorconfig"):
            global_all = True
            triggers.append("global policy (%s)" % rel)
            continue

        # ---- policy: project closure ----
        if rel.endswith(".csproj"):
            broad(proj, "project file (%s)" % rel)
            continue

        # ---- policy: EF model / migrations / DbContext / entities ----
        if ("/Migrations/" in rel
                or (".Data" in proj and ("DbContext" in fn or "EntityTypeConfiguration" in rel
                                         or "/Entities/" in rel))):
            target = "MangaIngestWithUpscaling.Data" if (".Data" in proj or proj == "") else proj
            broad(target, "EF model/migration/entity (%s)" % rel)
            continue

        # ---- policy: razor ----
        if rel.endswith(".razor") or rel.endswith(".cshtml"):
            if fn == "_Imports.razor":
                broad(proj, "razor imports (%s)" % rel)
                continue
            razor_src = git_show_or_null(repo, head_rev, rel)
            if razor_src is None:
                broad_projects.add("MangaIngestWithUpscaling.Tests.UI")
                broad_projects.add("MangaIngestWithUpscaling.Tests")
                triggers.append("razor unreadable (%s)" % rel)
                continue
            fe = inv.files.get(rel)
            if fe is not None and fe["component_name"] is not None:
                seed(fe["component_name"])
            for h in f.hunks:
                for l in h.added:
                    seed_line_text(l, is_razor=True)
            triggers.append("razor component mapping (%s -> %s)"
                            % (rel, os.path.splitext(fn)[0]))
            continue

        # ---- policy: resx ----
        if rel.endswith(".resx"):
            if "/Resources/" in rel and rel in inv.files:
                fe = inv.files[rel]
                for k in fe["resx_keys"]:
                    seed(k)
                if fe["component_name"] is not None:
                    seed(fe["component_name"])
                triggers.append("resx keys/component (%s: %d keys, component %s)"
                                % (rel, len(fe["resx_keys"]), fe["component_name"]))
            else:
                broad(proj, "resx outside Resources (%s)" % rel)
            continue

        # ---- policy: json / appsettings ----
        if "appsettings" in rel:
            broad(proj, "appsettings (%s)" % rel)
            continue
        if rel.endswith(".json"):
            broad(proj, "json resource (%s)" % rel)
            continue

        # ---- policy: razor scoped CSS -> the component it styles ----
        if rel.endswith(".razor.css"):
            razor_rel = rel[:-4]  # strip ".css"
            rfe = inv.files.get(razor_rel)
            if rfe is not None and rfe["component_name"] is not None:
                seed(rfe["component_name"])
                triggers.append("razor.css -> component (%s -> %s)" % (rel, rfe["component_name"]))
            else:
                broad(proj, "razor.css without matching component (%s)" % rel)
            continue

        if not rel.endswith(".cs"):
            broad(proj, "unmapped file type (%s)" % rel)
            continue

        # ---- C# source ----
        if f.is_comment_or_whitespace_only():
            continue
        has_pp, directive = f.has_preprocessor_change()
        if has_pp:
            broad(proj, "preprocessor directive (%s: %s)" % (rel, directive.strip()))
            continue

        # deleted or unreadable: try the old side; if the file had test methods
        # at HEAD nothing runs anyway
        src = None
        if f.status != "D":
            src = git_show_or_null(repo, head_rev, rel)
            if src is None:
                # working-tree fallback (CI checks out the head before calling)
                wt = read_worktree_file(repo, rel)
                if wt is not None and wt != "":
                    src = wt
        if src is None:
            old_src = git_show_or_null(repo, merge_base, rel)
            if old_src is None:
                broad(proj, "unreadable file (%s)" % rel)
                continue
            try:
                odecls, _, _ = parse_cs_source(old_src)
            except CsParseError:
                # Removed lines cannot be mapped to declarations: widen.
                broad(proj, "unparseable C# file (%s)" % rel)
                continue
            odecls = [d for d in odecls if d["kind"] in _DIFF_KINDS]
            olines = line_spans(old_src)
            any_enclosing = False
            for (ostart, olen) in f.old_ranges():
                if olen == 0 or ostart - 1 >= len(olines):
                    continue
                span = hunk_span(olines, ostart, olen)
                if span is None:
                    continue
                enclosing = smallest_enclosing(odecls, span)
                if enclosing is not None:
                    any_enclosing = True
                    seed(enclosing["name"])
                    for tn in enclosing["chain"]:
                        seed(tn)
            if not any_enclosing and odecls:
                # no declaration encloses the removed spans (e.g. only the
                # namespace header was in them): seed every old-side
                # declaration so the closure can still reach the file's tests
                for d in odecls:
                    seed(d["name"])
                    for tn in d["chain"]:
                        seed(tn)
            for h in f.hunks:
                for l in h.removed:
                    seed_line_text("-" + l, is_razor=False)
            triggers.append("deleted file (%s)" % rel)
            continue

        head_entry = inv.files.get(rel)
        try:
            decls, has_top, _ = parse_cs_source(src)
            head_parse_error = False
        except CsParseError:
            decls, has_top, head_parse_error = [], False, True
        if head_parse_error or (head_entry is not None and head_entry.get("parse_error")):
            # Declarations are unknown (the new-side parse failed, or the
            # HEAD inventory recorded a parse error): widen instead of
            # guessing. In particular a changed test file whose HEAD parse
            # failed must NOT silently take the helper path with empty seeds.
            broad(proj, "unparseable C# file (%s)" % rel)
            continue
        lines = line_spans(src)

        # top-level Program.cs -> startup wiring
        if fn == "Program.cs" and has_top:
            if _DYNAMIC_RE.search(src):
                broad(proj, "reflection-by-name patterns in changed file (%s)" % rel)
            seed_all_decls_in(head_entry)
            for h in f.hunks:
                for l in h.added + h.removed:
                    seed_line_text(l, is_razor=False)
            for dm in _DI_RE.finditer(src):
                seed(dm.group(1).split("<")[0].strip())
            boot_select.extend(inv.boot_sensitive)
            triggers.append("startup wiring, file-scoped (%s)" % rel)
            continue

        # test-infrastructure / test-file policy
        is_test_project = proj in TEST_PROJECT_SET
        head_has_tests = head_entry is not None and head_entry["has_test_methods"]

        if is_test_project and head_has_tests:
            # changed test file: select ALL test methods in it (HEAD inventory),
            # propagate its declaration names outward
            if head_entry is not None:
                s = selected.get(proj)
                if s is not None:
                    for d in head_entry["decls"]:
                        if d["is_test"] and d["test_key"] is not None:
                            s.add(d["test_key"])
            seed_all_decls_in(head_entry)
            for h in f.hunks:
                for l in h.added + h.removed:
                    seed_line_text(l, is_razor=False)
            triggers.append("changed test file (%s)" % rel)
            continue

        if is_test_project:
            # test helper/infra file without test methods: closure from its
            # declarations, NOT the whole suite
            seed_all_decls_in(head_entry)
            for h in f.hunks:
                for l in h.added + h.removed:
                    seed_line_text(l, is_razor=False)
            if (_DYNAMIC_RE.search(src) or "[CollectionDefinition" in src
                    or "IClassFixture<" in src or "ICollectionFixture<" in src):
                broad(proj, "test infrastructure with tricky features (%s)" % rel)
            else:
                triggers.append("test helper mapping (%s)" % rel)
            continue

        # production file: map hunks -> declarations
        diff_decls = [d for d in decls if d["kind"] in _DIFF_KINDS]
        any_using_hunk = False
        mapped_decls = 0
        unmapped_hunk = False
        content_hunks = 0
        attributed_hunks = 0
        for h in f.hunks:
            hunk_is_using = (any(l.strip() for l in h.added + h.removed)
                             and f.is_using_only_hunk(h))
            if hunk_is_using:
                any_using_hunk = True
                # a using change can only alter binding inside this file:
                # propagate from all its declarations
                for d in diff_decls:
                    seed(d["name"])
                    for tn in d["chain"]:
                        seed(tn)
                continue
            if ChangedFile.is_comment_or_blank_hunk(h):
                continue  # comment/blank-only: no semantic change
            if h.new_len == 0:
                continue
            content_hunks += 1
            span = hunk_span(lines, h.new_start, h.new_len)
            if span is None:
                continue
            enclosing = smallest_enclosing(diff_decls, span)
            if enclosing is None:
                # no single declaration encloses the hunk: seed all overlapping
                overlapping = [d for d in diff_decls
                               if d["start"] < span[1] and d["end"] > span[0]]
                for d in overlapping:
                    seed(d["name"])
                    for tn in d["chain"]:
                        seed(tn)
                if len(overlapping) == 0:
                    unmapped_hunk = True
                else:
                    attributed_hunks += 1
                continue
            mapped_decls += 1
            attributed_hunks += 1
            seed(enclosing["name"])
            for tn in enclosing["chain"]:
                seed(tn)
            for b in enclosing["base_names"]:
                seed(b)
            for l in h.added:
                seed_line_text("+" + l, is_razor=False)

        # old side (removed lines) for member deletions/renames
        if f.status != "D" and any(len(h.removed) > 0 for h in f.hunks):
            old_src = git_show_or_null(repo, merge_base, rel)
            if old_src is not None:
                try:
                    odecls, _, _ = parse_cs_source(old_src)
                except CsParseError:
                    # Removed lines cannot be mapped to old-side
                    # declarations: widen instead of under-selecting.
                    broad(proj, "unparseable C# file (%s)" % rel)
                    continue
                odecls = [d for d in odecls if d["kind"] in _DIFF_KINDS]
                olines = line_spans(old_src)
                for (ostart, olen) in f.old_ranges():
                    if olen == 0 or ostart - 1 >= len(olines):
                        continue
                    span = hunk_span(olines, ostart, olen)
                    if span is None:
                        continue
                    enclosing = smallest_enclosing(odecls, span)
                    if enclosing is not None:
                        seed(enclosing["name"])
                        for tn in enclosing["chain"]:
                            seed(tn)
                for h in f.hunks:
                    for l in h.removed:
                        seed_line_text("-" + l, is_razor=False)

        if any_using_hunk and mapped_decls == 0:
            triggers.append("using directives (%s) — mapped to all file declarations" % rel)
        if unmapped_hunk:
            broad(proj, "unmapped hunks (%s)" % rel)

        # dynamic-dispatch patterns in the changed file -> project closure
        if _DYNAMIC_RE.search(src):
            broad(proj, "reflection-by-name patterns in changed file (%s)" % rel)

        # DI registrations: service type names join the seeds
        for dm in _DI_RE.finditer(src):
            seed(dm.group(1).split("<")[0].strip())

        if content_hunks > 0 and attributed_hunks == 0:
            broad(proj, "no hunks attributed to declarations (%s)" % rel)

    # ---- closure BFS (generation-based, depth-limited) ----
    capped = False
    visited_names = set()
    affected = set()

    def accept(n):
        if n is None:
            return False
        if n in visited_names:
            return False
        visited_names.add(n)
        ids = inv.index.get(n)
        if not ids:
            return False
        if len(ids) > max_index:
            return False
        return True

    cap = int(len(inv.decls) * 0.6)
    current = [s for s in seeds if accept(s)]
    depth = 0
    while depth <= max_depth and current:
        nxt = []
        for name in current:
            for did in inv.index[name]:
                if did in affected:
                    continue
                affected.add(did)
                d = inv.decls[did]
                # Affected test methods go into the per-project SELECTION set
                # (impact-v2 Program.cs closure BFS), not inv.totals — the
                # latter is the all-methods denominator and would silently drop
                # every closure-selected test.
                if d["is_test"] and d["test_key"] is not None:
                    s = selected.get(d["project"])
                    if s is not None:
                        s.add(d["test_key"])
                if depth < max_depth and d["name"] is not None and accept(d["name"]):
                    nxt.append(d["name"])
        current = nxt
        if len(affected) > cap:
            capped = True
            proj_set = {inv.decls[i]["project"] for i in affected}
            for p in proj_set:
                if p in AFFECTED_BY_PROJECT:
                    for x in AFFECTED_BY_PROJECT[p]:
                        broad_projects.add(x)
            triggers.append("closure cap exceeded (%d declarations) — widened project closures"
                            % len(affected))
            break
        depth += 1

    # scanner tests: any production change inside their scan scope
    for f2 in files:
        p2 = project_of(f2.path.replace("\\", "/"))
        if p2 == "" or p2 in TEST_PROJECT_SET:
            continue
        for tp, keys in inv.scanner_tests.items():
            if p2 in FORWARD_CLOSURE[tp]:
                selected[tp].update(keys)

    # boot-sensitive tests selected explicitly (Program.cs startup wiring)
    for (bp, bk) in boot_select:
        if bp in selected:
            selected[bp].add(bk)

    # broad + global widening
    for p in broad_projects:
        if p in inv.totals:
            selected[p].update(inv.totals[p])
    if global_all:
        for p in TEST_PROJECTS:
            selected[p].update(inv.totals[p])

    # deterministic, first-occurrence-preserving dedup
    fallbacks = list(dict.fromkeys(triggers))

    projects_out = {}
    total_sel = 0
    total_all = 0
    for p in TEST_PROJECTS:
        # internal keys are test_key ('ClassFqn::Method'); the output contract
        # (module docstring schema, impact_report.py TRX comparison) wants the
        # dot FQN form. Conversion is injective; set() dedups defensively.
        keys = sorted({k.replace("::", ".") for k in selected[p]})
        tot = len(inv.totals[p])
        projects_out[p] = {
            "total_methods": tot,
            "selected_count": len(keys),
            "selected_methods": keys,
        }
        total_sel += len(keys)
        total_all += tot

    return {
        "projects": projects_out,
        "totals": {"total_methods": total_all, "selected_methods": total_sel},
        "fallbacks": fallbacks,
        "changed_file_count": len(files),
        "capped": capped,
        "global_all": global_all,
        "seed_count": len(seeds),
        "affected_decl_count": len(affected),
    }


# ---------------------------------------------------------------------------
# output + CLI
# ---------------------------------------------------------------------------

def build_output(base, head, result, duration_ms):
    return {
        "version": VERSION,
        "base": base,
        "head": head,
        "projects": result["projects"],
        "totals": result["totals"],
        "fallbacks": result["fallbacks"],
        "changed_file_count": result["changed_file_count"],
        "duration_ms": duration_ms,
    }


def build_summary(base, head, payload):
    totals = payload["totals"]
    lines = [
        "# Test-impact prediction (advisory)",
        "",
        "**advisory/shadow mode — no tests are skipped.** Every CI test job "
        "still runs its full suite; this prediction only estimates which test "
        "methods a future `--filter-method` run would select.",
        "",
        "- base: `%s`" % payload["base"],
        "- head: `%s`" % payload["head"],
        "- changed files: %d" % payload["changed_file_count"],
        "- duration: %d ms" % payload["duration_ms"],
        "",
        "| Project | Selected | Total | Percent |",
        "| --- | ---: | ---: | ---: |",
    ]
    for p, info in payload["projects"].items():
        tot = info["total_methods"]
        sel = info["selected_count"]
        pct = round(100.0 * sel / tot, 1) if tot > 0 else 0.0
        lines.append("| %s | %d | %d | %s%% |" % (p, sel, tot, pct))
    ta = totals["total_methods"]
    ts = totals["selected_methods"]
    tpct = round(100.0 * ts / ta, 1) if ta > 0 else 0.0
    lines.append("| **TOTAL** | **%d** | **%d** | **%s%%** |" % (ts, ta, tpct))
    lines.append("")
    if payload["fallbacks"]:
        lines.append("## Fallback triggers")
        lines.append("")
        for t in payload["fallbacks"]:
            lines.append("- %s" % t)
        lines.append("")
    else:
        lines.append("No fallback triggers fired.")
        lines.append("")
    return "\n".join(lines)


def main(argv=None):
    ap = argparse.ArgumentParser(
        description="Advisory (shadow-mode) test-impact prediction. "
                    "Never filters or skips tests.")
    ap.add_argument("--repo", required=True, help="repository working tree")
    ap.add_argument("--base", required=True, help="base revision (sha)")
    ap.add_argument("--head", required=True, help="head revision (sha)")
    ap.add_argument("--output", required=True, help="prediction JSON path")
    ap.add_argument("--summary", help="optional Markdown summary path")
    ap.add_argument("--max-index", type=int, default=150,
                    help="ambiguous-name index cap (default 150)")
    ap.add_argument("--max-depth", type=int, default=1,
                    help="reverse-reference propagation depth (default 1)")
    ap.add_argument("--workers", type=int, default=0,
                    help="inventory parse workers (0 = cpu count, 1 = single thread)")
    args = ap.parse_args(argv)

    t0 = time.monotonic()
    repo = os.path.abspath(args.repo)
    if not os.path.isdir(repo):
        ap.error("--repo is not a directory: %s" % repo)

    workers = args.workers if args.workers > 0 else (os.cpu_count() or 1)

    rc, mb = run_git(repo, ["merge-base", args.base, args.head])
    merge_base = mb.strip() if rc == 0 else args.base

    inv = build_inventory(repo, make_project_of(repo), workers=workers)

    result = analyze_commit(repo, inv, args.base, args.head, merge_base,
                            make_project_of(repo), args.max_index, args.max_depth)
    duration_ms = int((time.monotonic() - t0) * 1000)

    payload = build_output(args.base, args.head, result, duration_ms)

    out_dir = os.path.dirname(os.path.abspath(args.output))
    if out_dir:
        os.makedirs(out_dir, exist_ok=True)
    with open(args.output, "w", encoding="utf-8") as fh:
        json.dump(payload, fh, indent=2, ensure_ascii=False)
        fh.write("\n")

    if args.summary:
        sdir = os.path.dirname(os.path.abspath(args.summary))
        if sdir:
            os.makedirs(sdir, exist_ok=True)
        with open(args.summary, "w", encoding="utf-8") as fh:
            fh.write(build_summary(args.base, args.head, payload))

    t = payload["totals"]
    print("[test-impact] advisory/shadow mode — no tests are skipped")
    print("[test-impact] inventory: %d files, %d declarations, %d test methods (%d ms)"
          % (len(inv.files), len(inv.decls), t["total_methods"], inv.build_ms))
    print("[test-impact] changed files: %d | seeds: %d | affected decls: %d"
          % (payload["changed_file_count"], result["seed_count"],
             result["affected_decl_count"]))
    print("[test-impact] selected %d/%d test methods | total %d ms | output: %s"
          % (t["selected_methods"], t["total_methods"], duration_ms, args.output))
    return 0


if __name__ == "__main__":
    sys.exit(main())
