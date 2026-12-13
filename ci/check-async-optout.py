#!/usr/bin/env python3
"""Every async method with an [AsyncMethodBuilder] attribute must also carry [RuntimeAsyncMethodGeneration(...)].

Under the .NET 11 runtime-async feature the compiler ignores the builder of a method without that attribute, so a pooled
method silently loses its pool (review backlog B11 and finding N20, docs/performance/net11-runtime-async-review-2026-12-09.md).
This is the source-level twin of Princz.Outbox.Test/TestCases/AsyncLoweringGuardTests.cs: it covers every .cs file in the
repository, including benchmark hosts and experiments that the test project does not reference, and needs no build.

Accepted arguments: the literal false, OutboxAsyncLowering.PooledRuntimeAsync or OutboxAsyncLowering.PublisherRuntimeAsync.
A method that must not carry the opt-out (a canary) puts the comment `// async-optout: allow <reason>` in its attribute block.
An [AsyncMethodBuilder] on a type (a custom task-like type) is not a method and is skipped.

Usage: python3 ci/check-async-optout.py [ROOT]   (default: the repository root)
       python3 ci/check-async-optout.py --self-test
Exit 0 when every block is paired, 1 otherwise. Standard library only; reads files, writes nothing.
"""
import os
import re
import sys

SKIP_DIRS = {".git", ".claude", ".vs", ".idea", "bin", "obj", "artifacts", "node_modules", "BenchmarkDotNet.Artifacts"}
BUILDER = re.compile(r"\bAsyncMethodBuilder(?:Attribute)?\s*\(")
OPT_OUT = re.compile(r"\bRuntimeAsyncMethodGeneration(?:Attribute)?\s*\(\s*([^)]*?)\s*\)")
ACCEPTED = {"false", "OutboxAsyncLowering.PooledRuntimeAsync", "OutboxAsyncLowering.PublisherRuntimeAsync"}
ALLOW = "async-optout: allow"
TYPE_DECL = re.compile(r"\b(class|struct|interface|record|enum|delegate)\b")


def _normalize(argument):
    """OutboxAsyncLowering may be written with its namespace: global::Princz.Outbox.OutboxAsyncLowering.X."""
    argument = argument.removeprefix("global::")
    return argument.removeprefix("Princz.Outbox.") if argument.startswith("Princz.Outbox.OutboxAsyncLowering.") else argument


def _is_block_line(stripped):
    """Lines that can sit inside an attribute list: attributes, preprocessor lines and plain comments."""
    return stripped.startswith("[") or stripped.startswith("#") or (stripped.startswith("//") and not stripped.startswith("///"))


def check_text(text, path="<text>"):
    """Returns (blocks checked, problems) for one file's source."""
    lines = text.splitlines()
    problems, seen, checked = [], set(), 0
    for i, line in enumerate(lines):
        stripped = line.strip()
        if not stripped.startswith("[") or not BUILDER.search(stripped):
            continue
        start = i
        while start > 0 and _is_block_line(lines[start - 1].strip()):
            start -= 1
        end = i
        while end + 1 < len(lines) and _is_block_line(lines[end + 1].strip()):
            end += 1
        if start in seen:
            continue
        seen.add(start)
        declaration = lines[end + 1] if end + 1 < len(lines) else ""
        keyword = TYPE_DECL.search(declaration)
        if keyword and "(" not in declaration[:keyword.start()]:
            continue  # a builder on a task-like type, not on a method
        checked += 1
        block = "\n".join(lines[start:end + 1])
        if ALLOW in block:
            continue
        arguments = [_normalize(m.group(1)) for m in OPT_OUT.finditer(block)]
        where = f"{path}:{i + 1}"
        if not arguments:
            problems.append(f"{where}: [AsyncMethodBuilder] without [RuntimeAsyncMethodGeneration(false)]: {declaration.strip()}")
        elif any(a not in ACCEPTED for a in arguments):
            problems.append(f"{where}: [RuntimeAsyncMethodGeneration({', '.join(arguments)})] is not one of {sorted(ACCEPTED)}")
    return checked, problems


def check_tree(root):
    checked, problems = 0, []
    for directory, dirs, files in os.walk(root):
        dirs[:] = sorted(d for d in dirs if d not in SKIP_DIRS)
        for name in sorted(files):
            if not name.endswith(".cs"):
                continue
            path = os.path.join(directory, name)
            with open(path, encoding="utf-8-sig") as f:
                n, found = check_text(f.read(), os.path.relpath(path, root))
            checked += n
            problems += found
    return checked, problems


def self_test():
    ok = """
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(false)]
    public async ValueTask<int> A() { }
#if OUTBOX_PUBLISHER_BCL
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#else
    [AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]
#endif
    [RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PublisherRuntimeAsync)]
    private async ValueTask<int> B() { }
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    [System.Runtime.CompilerServices.RuntimeAsyncMethodGeneration(false)]
    private async ValueTask C() { }
    // async-optout: allow (canary)
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<int> D() { }
    [AsyncMethodBuilder(typeof(PooledValueTaskMethodBuilder<>))]
    public readonly struct PooledValueTask<T> { }
    /// <summary>The [AsyncMethodBuilder(typeof(X))] attribute in a doc comment is text.</summary>
    public void E() { }
"""
    bad = """
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> Missing() { }
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    [RuntimeAsyncMethodGeneration(true)]
    public async ValueTask<int> True() { }
"""
    n, problems = check_text(ok)
    assert (n, problems) == (4, []), (n, problems)
    n, problems = check_text(bad)
    assert n == 2 and len(problems) == 2 and "Missing" in problems[0] and "(true)" in problems[1], (n, problems)
    print("self-test passed")


def main(argv):
    if argv[1:] == ["--self-test"]:
        self_test()
        return 0
    root = argv[1] if len(argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    checked, problems = check_tree(root)
    for problem in problems:
        print(problem)
    print(f"check-async-optout: {checked} [AsyncMethodBuilder] methods, {len(problems)} without a valid opt-out")
    return 1 if problems or checked == 0 else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
