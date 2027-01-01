"""Minimal reader and writer for the KiCad S-expression file format.

A list is a Python list. A quoted string is the class Q (a str). All other atoms are plain str.
"""


class Q(str):
    """A quoted string atom."""


def parse(text):
    pos = 0
    n = len(text)
    stack = [[]]
    while pos < n:
        c = text[pos]
        if c in ' \t\r\n':
            pos += 1
        elif c == '(':
            new = []
            stack[-1].append(new)
            stack.append(new)
            pos += 1
        elif c == ')':
            stack.pop()
            pos += 1
        elif c == '"':
            pos += 1
            out = []
            while text[pos] != '"':
                if text[pos] == '\\':
                    pos += 1
                    out.append({'n': '\n', 't': '\t'}.get(text[pos], text[pos]))
                else:
                    out.append(text[pos])
                pos += 1
            pos += 1
            stack[-1].append(Q(''.join(out)))
        else:
            start = pos
            while pos < n and text[pos] not in ' \t\r\n()':
                pos += 1
            stack[-1].append(text[start:pos])
    return stack[0][0]


def dump(node, indent=0):
    if isinstance(node, Q):
        return '"' + node.replace('\\', '\\\\').replace('"', '\\"').replace('\n', '\\n') + '"'
    if not isinstance(node, list):
        return str(node)
    simple = all(not isinstance(x, list) for x in node)
    if simple:
        return '(' + ' '.join(dump(x) for x in node) + ')'
    pad = '\t' * (indent + 1)
    parts = ['(' + dump(node[0])]
    head = True
    for x in node[1:]:
        if head and not isinstance(x, list):
            parts[0] += ' ' + dump(x)
        else:
            head = False
            parts.append(pad + dump(x, indent + 1))
    return '\n'.join(parts) + '\n' + '\t' * indent + ')'


def find(node, name):
    return [x for x in node[1:] if isinstance(x, list) and x and x[0] == name]


def first(node, name):
    r = find(node, name)
    return r[0] if r else None
