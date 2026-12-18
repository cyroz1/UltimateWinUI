"""Tiny PowerShell lexer for the catalog generator.

The generator does a lot of line and regex surgery on upstream script
text, and doing that blind is how real bugs shipped: `clean_body`
stripped `Pause`/`exit` lines inside single-quoted here-strings (which
are often whole second scripts destined for RunOnce), brace matching
counted braces inside .reg here-strings, and signature extraction read
registry writes out of here-string payloads the outer script never
performs itself.

This module is deliberately small. It knows about here-strings,
single/double quoted strings, line comments and block comments, which
is everything the generator needs to (a) transform only real code and
(b) count braces without being fooled by string contents. It is not a
PowerShell parser and should not grow into one.
"""

import re

# A here-string opener must end its line in PowerShell; the terminator
# must start its line. Anchoring on both facts keeps `-replace "@",...`
# and escaped inner terminators ("`'@") from matching.
_HS_OPEN = re.compile(r"@(['\"])[ \t]*\r?\n")
_HS_ASSIGN = re.compile(r"\$([A-Za-z_][\w]*)\s*=\s*@(['\"])[ \t]*\r?\n")


def here_strings(text: str):
    """Return [{start, end, quote, var, content_start, content_end}].

    `start`/`end` cover the whole literal including the @' and '@
    markers; content_* covers just the payload. `var` is the variable
    name when the literal is a plain `$x = @'...` assignment, else None.
    Unterminated here-strings raise: silently treating the rest of the
    file as code is exactly the failure this module exists to prevent.
    """
    spans = []
    i = 0
    while True:
        m = _HS_OPEN.search(text, i)
        if not m:
            return spans
        quote = m.group(1)
        term = re.compile(r"(?m)^" + re.escape(quote) + r"@")
        t = term.search(text, m.end())
        if not t:
            raise ValueError(f"unterminated here-string at offset {m.start()}")
        line_start = text.rfind("\n", 0, m.start()) + 1
        assign = _HS_ASSIGN.search(text[line_start:m.end()])
        spans.append({
            "start": m.start(),
            "end": t.end(),
            "quote": quote,
            "var": assign.group(1) if assign else None,
            "content_start": m.end(),
            "content_end": t.start(),
        })
        i = t.end()


def mask(text: str, strings: bool = True, comments: bool = True) -> str:
    """Blank out here-strings (and optionally quoted strings/comments),
    preserving length and newlines so offsets and line numbers in the
    masked text line up with the original.
    """
    chars = list(text)

    def blank(a, b):
        for j in range(a, b):
            if chars[j] != "\n":
                chars[j] = " "

    for s in here_strings(text):
        blank(s["start"], s["end"])
    if not (strings or comments):
        return "".join(chars)

    masked = "".join(chars)
    i, n = 0, len(masked)
    while i < n:
        c = masked[i]
        if comments and masked.startswith("<#", i):
            j = masked.find("#>", i + 2)
            j = n if j < 0 else j + 2
            blank(i, j)
            i = j
            continue
        if comments and c == "#" and (i == 0 or masked[i - 1] in " \t\r\n;|({"):
            j = masked.find("\n", i)
            j = n if j < 0 else j
            blank(i, j)
            i = j
            continue
        if strings and c in "'\"":
            j = i + 1
            while j < n:
                if c == '"' and masked[j] == "`":
                    j += 2
                    continue
                if masked[j] == c:
                    if c == "'" and masked[j + 1:j + 2] == "'":
                        j += 2
                        continue
                    break
                if masked[j] == "\n":
                    break
                j += 1
            blank(i, min(j + 1, n))
            i = j + 1
            continue
        i += 1
    return "".join(chars)


def transform_code(text: str, fn) -> str:
    """Apply fn to the parts of `text` outside here-strings only."""
    out = []
    pos = 0
    for s in here_strings(text):
        out.append(fn(text[pos:s["start"]]))
        out.append(text[s["start"]:s["end"]])
        pos = s["end"]
    out.append(fn(text[pos:]))
    return "".join(out)


def brace_depths(text: str):
    depths = []
    depth = 0
    for line in mask(text).splitlines(keepends=True):
        depths.append(depth)
        depth += line.count("{") - line.count("}")
    return depths


def match_brace(text: str, open_index: int) -> int:
    """Index just past the `}` matching the `{` at open_index."""
    masked = mask(text)
    depth = 0
    for j in range(open_index, len(masked)):
        if masked[j] == "{":
            depth += 1
        elif masked[j] == "}":
            depth -= 1
            if depth == 0:
                return j + 1
    raise ValueError(f"unbalanced braces from offset {open_index}")


def function_definitions(text: str):
    """{name_lower: (name, start, end)} for functions defined in real code
    (definitions inside here-string payloads do not count)."""
    masked = mask(text)
    defs = {}
    for m in re.finditer(r"(?im)^[ \t]*function\s+([A-Za-z][\w-]*)\s*(?:\([^)]*\))?\s*\{", masked):
        end = match_brace(text, masked.index("{", m.start()))
        defs[m.group(1).lower()] = (m.group(1), m.start(), end)
    return defs
