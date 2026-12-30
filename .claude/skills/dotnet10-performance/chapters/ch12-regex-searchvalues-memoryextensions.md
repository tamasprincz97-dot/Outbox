# Chapter 12: Searching: Regex, SearchValues, MemoryExtensions
<!-- source: performance-improvements-in-net-10.md lines 5915-6826 -->

## Core Idea
The .NET 10 regex optimizer removes work you did not know you were asking for. It makes more loops atomic, deletes useless captures and assertions, and turns alternations into sets or `?` loops. It also uses anchors found inside lookaheads to find starting positions. Underneath, `SearchValues` and new comparer-accepting `MemoryExtensions` overloads give faster vectorized search to `Regex`, LINQ, `Uri` and encoders. Write the natural pattern or call. The engine canonicalizes it. Hand-tuning is needed only where it would change semantics.

## Frameworks Introduced
- **Auto-atomicity**: the engine rewrites a backtracking construct as an atomic group `(?>...)` when it can prove no backtracking would ever succeed.
  - When it applies: a loop whose possible "give-back" characters are disjoint from what follows it. Example: `\s+\S+` becomes `(?>\s+)\S+`.
  - .NET 10 extensions:
    - **Unicode-category disjointness** (#117869): `\w*\p{Sm}` now becomes atomic. `\w` is 8 categories and none of them is `Sm`.
    - **Subsets of `\w` before `\b`** (#117892): `[a-zA-Z]+\b` becomes atomic. Before, only `\w+\b` and `\d+\b` did.
    - **Multi-node loops** (#117943): loops over groups, captures and concatenations, e.g. `([a-z]+ )+[A-Z]`. Before, only single-char loops were handled.
    - **Boundaries no longer force a look-past** (#118191): `\b`/`\B` count as guaranteeing what comes next.
  - Criteria for a multi-node loop: the loop's **end** must be disjoint from what follows it. Its **start** must also be disjoint from what follows. Because the loop can follow itself, its start and end must be disjoint from each other.
  - Counter-examples: `([a-z][0-9])+a1` on `"b2a1"` and `^(a|ab)+$` on `"aba"`. Making either atomic would break the match.
  - Nullable `subsequent` (e.g. `a*b*\w`): the engine keeps checking past each node that can match empty.
  - Reach: about 7% of ~20,000 real NuGet patterns gained from multi-node atomicity. Over 70% now have at least one construct made atomic. Only about 100 of them used an explicit atomic group.
- **Dead-construct elimination**:
  - A capture group inside a *negative* lookaround with no backreference inside it is removed (#118084). Example: `(?<!(access|auth)\s)token`.
  - A positive lookaround around something already zero-width is removed: `(?=$)` becomes `$` (#118091).
  - Loops around zero-width assertions with no capture inside (#118079, #118111): lower bound 0 removes the whole loop (`\b?`). Upper bound > 1 drops the loop and keeps the assertion once (`(?=abc)*`).
  - Repeated assertions written out by hand collapse: `\b\b` becomes `\b` (#118083).
  - Limits: a loop that contains a capture is kept. .NET records **every** capture iteration, so `^(?=(\w+)){3}abc$` yields 3 captures for group 1.
- **Context-specialized `\b`** (#118105): emits `IsPreWordCharBoundary`/`IsPostWordCharBoundary` when the next or previous construct already proves a word char. Each one does half the work of `IsBoundary`.
- **Alternation canonicalization**:
  - Negated sets now merge (#118109): `.|\n` becomes the any-char set, as `[\s\S]` already did.
  - Empty branches become optional loops (#118087): `X|` becomes `X?` and `|X` becomes `X??`. So `\r\n|\r` → `\r(?:\n|)` → `\r(?>\n?)`.
  - Anchors are factored out of alternation branches (#112107): `^abc|^abd` becomes `^ab[cd]`.
- **Lookahead-aware start-position search** (#112107): `TryFindNextPossibleStartingPosition` now looks inside a leading positive lookahead. `(?=^)hello` becomes a `pos == 0` check, not an `IndexOf("hello")` scan.
- **Lazy any-char loop bug fix** (#118373, `RegexOptions.Compiled` only): `.*?` followed by a literal now emits `IndexOf("*/")`. Before, it emitted an `IndexOfAnyInRange(0, 0xFFFF)` that matched every char.
- **Repeaters use `ContainsAnyExcept`** (#112065): `[0-9a-f]{32}` validates with `ContainsAnyExcept`, not `IndexOfAnyExcept(...) >= 0`. No index is computed.
- **CA1874 / CA1875** (roslyn-analyzers#7547): CA1874 flags `Regex.Match(...).Success` and suggests `IsMatch`. CA1875 flags `Regex.Matches(...).Count` and suggests `Count`.
- **`SearchValues<byte>` 4-5 target nibble shuffle** (#106900)
  - When it applies: 4 or 5 non-contiguous target bytes whose low nibbles are unique.
  - How: one shuffle + one compare, instead of 4 vector compares.
- **`SearchValues<char>` probabilistic map on AVX-512** (#107798): a Bloom-filter path with fewer shuffle, shift and permute instructions.
- **`SearchValues<string>` (Teddy + single-string)**:
  - AVX-512 `PermuteVar64x8x2` replaces two instructions (#107819).
  - Arm64 `UnzipEven` replaces `ExtractNarrowingSaturateUpper` (#118110).
  - Case-insensitive search skips verification where false positives are impossible (#108368).
  - Specialized verification for needles up to 16 chars, up from 8 (#108365).
  - A **packed** ASCII single-string variant (#118108).
- **Comparer-accepting `MemoryExtensions`** (#110197): about 30 overloads with no `IEquatable<T>`/`IComparable<T>` constraint. They take an optional `IEqualityComparer<T>?`/`IComparer<T>`. A default or null comparer still gets the vectorized path. LINQ `Enumerable.Contains(..., comparer)` on arrays and lists now uses them.
- **`CountAny` / `ReplaceAny`** (#112951): new `MemoryExtensions` APIs.

## Key Concepts
- **Backtracking vs non-backtracking engine**: interpreter, `Compiled` and `[GeneratedRegex]` all backtrack. `RegexOptions.NonBacktracking` is an automaton with an O(N) worst case. It has no backreferences.
- **Atomic group `(?>...)`**: a group that is never backtracked into once exited. It works like a possessive quantifier.
- **Disjoint sets**: two character classes with no common char. Proving disjointness is what makes auto-atomicity possible.
- **Nullable node**: a node that can match the empty string, e.g. `b*`. The atomicity check must look past it.
- **Zero-width assertion**: an anchor, boundary or lookaround. It tests the current position and consumes nothing.
- **`TryFindNextPossibleStartingPosition` / `TryMatchAtCurrentPosition`**: the vectorized "where could a match start" scan, and the full match at one position.
- **Repeater**: a loop with equal bounds, `X{N}`, or the same construct written out N times.
- **Teddy**: a SIMD multi-substring search algorithm behind `SearchValues<string>`.
- **Probabilistic map**: a Bloom filter over a char's two bytes. It quickly rules out chars that cannot be in the set.
- **Packed search**: drops the upper zero byte of ASCII `char`s, so twice as many fit per vector.

## Mental Models
- Think of the regex optimizer as a compiler. It turns your idiomatic pattern into what an expert would write: atomic groups, non-capturing groups, sets. Write for clarity and check the result in the `[GeneratedRegex]` XML comments ("greedily" vs "atomically").
- Use `IsMatch` for yes/no, `Count` for how many, `EnumerateMatches` for positions, and `Match` only when you need captures. With `NonBacktracking` each step up costs more.
- Use `SearchValues.Create(...)` once, in a `static readonly` field, for any value set you search repeatedly: bytes, chars, or multiple strings with `StringComparison`. `Regex` already does this for literal alternations such as `(?i)hello|world`.
- In generic code with unconstrained `T` or a custom comparer, call the `MemoryExtensions` comparer overloads directly. Do not hand-roll a loop.

## Anti-patterns
- **`Regex.Match(...).Success`** (CA1874): it allocates a `Match`. Use `IsMatch`.
- **`Regex.Matches(...).Count`** (CA1875): it materializes every match. Use `Count`. On `NonBacktracking` that cut 665 MB allocated to 0 B.
- **Grouping with capturing parens when you do not read the capture**: the engine only removes them inside negative lookarounds. Elsewhere use `(?:...)` or `RegexOptions.ExplicitCapture`.
- **Wrapping assertions in loops** (`\b?`, `(?=x)*`, `\b\b`): this is now a no-op in .NET 10, but it was never needed. A capture inside such a loop keeps the repeated work.
- **Manually adding `(?>...)` "for speed"**: .NET 10 already does it where it is safe. Add it by hand only when you *want* the semantic change.
- **`IndexOfAnyExcept(...) >= 0`**: use `ContainsAnyExcept`, which does not compute the index.
- **Patterns from untrusted sources on a backtracking engine without a timeout**: auto-atomicity reduces catastrophic backtracking but does not remove it. Use a timeout or `NonBacktracking`.

## Code Examples
```csharp
private static readonly Regex s_regex = new Regex(@"\s+\S+", RegexOptions.Compiled);

[Benchmark]
public int Count() => s_regex.Count(s_input); // s_input = 100 spaces
```
- **What it demonstrates**: `\s` and `\S` are disjoint, so `\s+` becomes atomic and fails once, not 100 times. 183 ns to 69 ns.

```csharp
// .NET 10 source-generator output for \r\n|\r
// Match '\n' atomically, optionally.
if ((uint)slice.Length > (uint)1 && slice[1] == '\n')
{
    slice = slice.Slice(1);
    pos++;
}
```
- **What it demonstrates**: an alternation with a backtracking label became `\r(?>\n?)`, a single branchless-style check.

```csharp
private static readonly SearchValues<string> s_needles =
    SearchValues.Create(["Sherlock Holmes"], StringComparison.OrdinalIgnoreCase);

public bool ContainsAny() => s_haystack.AsSpan().ContainsAny(s_needles);
```
- **What it demonstrates**: a single-string, case-insensitive ASCII search hits the new packed path. 58.4 us to 16.3 us.

## Reference Tables
| Pattern / API | .NET 9 | .NET 10 | Ratio | Optimization |
| --- | --- | --- | --- | --- |
| `\s+\S+` on 100 spaces | 183.31 ns | 69.23 ns | 0.38 | category disjointness |
| `^[A-Za-z]+\b` | 116.57 ns | 21.74 ns | 0.19 | `\w`-subset before `\b` |
| `([a-z]+ )+[A-Z]` (Twain) | 573.4 ms | 504.6 ms | 0.88 | multi-node atomic loop |
| `(?=.*\bTwain\b.*\bConnecticut\b)*.*Mark` | 3,226.024 ms | 6.605 ms | 0.002 | loop around assertion removed |
| `\ba\b` IgnoreCase | 20.58 ms | 19.25 ms | 0.94 | pre/post boundary helpers |
| `/\*(?:.\|\n)*?\*/` | 344.80 ns | 93.59 ns | 0.27 | `.\|\n` to any-set + #118373 |
| `ab\|a` | 23.35 ms | 18.73 ms | 0.80 | `X\|` to `X?` |
| `(?=^)hello` | 2,383,784.95 ns | 17.43 ns | ~0.000 | anchor from lookahead |
| `SearchValues<byte>` `"\0\r&<"` count | 3.704 ms | 2.668 ms | 0.72 | nibble shuffle |
| `SearchValues<char>` `"ßäöüÄÖÜ"` | 437.7 ns | 404.7 ns | 0.92 | AVX-512 prob. map |
| `Regex("the", IgnoreCase)` count | 9.881 ms | 7.799 ms | 0.79 | single-string verify |
| `Regex("something", IgnoreCase)` count | 2.466 ms | 2.027 ms | 0.82 | single-string verify |
| `SearchValues<string>` ContainsAny | 58.41 us | 16.32 us | 0.28 | packed variant |
| `IEnumerable<int>.Contains(x, EqualityComparer.Default)` 1M | 213.94 us | 67.86 us | 0.32 | comparer `MemoryExtensions` |
| `string.Normalize()` | 104.93 ns | 88.94 ns | 0.85 | `IndexOfAnyInRange` |
| `HttpUtility.UrlDecode` | 59.42 ns | 54.26 ns | 0.91 | `IndexOfAnyInRange` + no alloc |

| .NET 10, `\b\w+\b` NonBacktracking | Mean | Allocated |
| --- | --- | --- |
| `Matches(s).Count` | 680.4 ms | 665,530,176 B |
| `Count(s)` | 219.0 ms | 0 B |

## Worked Example
**`\w*\p{Sm}`: a word followed by a math symbol.**
1. **.NET 9**: the optimizer could not reason about Unicode-category sets. The generator comment says "word character **greedily**". The emitted loop saves `charloop_starting_pos`/`charloop_ending_pos` and has a `CharLoopBacktrack:` label with a timeout check. On failure it gives back one char at a time and retries `\p{Sm}` at each one.
2. **.NET 10** (#117869): `\w` = {Lu, Ll, Lt, Lm, Lo, Mn, Nd, Pc}, so it is disjoint from `Sm`. The comment now says "word character **atomically**". The loop is a plain `while (IsWordChar(slice[i])) i++;` and a slice. There are no position bookkeeping variables and no backtrack label.
3. **Effect**: on failure the cost is O(run length) instead of O(run length x tail cost). The same kind of change gave `\s+\S+` 0.38x and `^[A-Za-z]+\b` 0.19x.
4. **How to verify on your own patterns**: use `[GeneratedRegex]` and read the generated XML comment for "atomically". Benchmark `Count()` with `--runtimes net9.0 net10.0`.

## Key Takeaways
1. Upgrade gets you large regex wins with no pattern changes. Do not add atomic groups, non-capturing groups or `[\s\S]` tricks by hand just for speed.
2. Fix CA1874/CA1875: `IsMatch` over `Match().Success`, `Count` over `Matches().Count`. It is a free 3x and zero allocations on `NonBacktracking`.
3. Prefer `[GeneratedRegex]`. Its XML comments show which constructs became atomic, so you can audit what the optimizer did.
4. Cache `SearchValues<T>` in a `static readonly` field for repeated searches. `SearchValues<string>` with `OrdinalIgnoreCase` is now much faster for ASCII single needles.
5. Generic code with unconstrained `T` or a comparer now has vectorized `MemoryExtensions` overloads. LINQ `Contains(value, comparer)` on arrays is 3x faster.
6. Keep timeouts or `NonBacktracking` for untrusted patterns or inputs. Auto-atomicity reduces backtracking but guarantees nothing.

## Connects To
- **Ch 6**: AVX-512/Arm64 ISA use. The Teddy permutes and the `UnzipEven` swap are instruction-selection wins.
- **Ch 9**: LINQ `Contains` sends span-able sources to the new `MemoryExtensions` overloads.
- **Ch 11**: `Uri` ctor and HTTP header checks use `SearchValues`.
- **Ch 13**: `System.Text.Encodings.Web` (`JavaScriptEncoder`, `HtmlEncoder`) now scans with `SearchValues` (#114494). This affects JSON escaping.
- **Regex source generator**: https://learn.microsoft.com/dotnet/standard/base-types/regular-expression-source-generators
- **CA1874/CA1875**: https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca1874

## Key PRs
- `dotnet/runtime#117869`: Unicode-category set disjointness for auto-atomicity.
- `dotnet/runtime#117943`: auto-atomicity for multi-node loops (start/end/self-disjoint criteria).
- `dotnet/runtime#118084` / `#118091` / `#118079` / `#118111`: removes dead captures and assertions.
- `dotnet/runtime#118105`: context-specialized `\b` checks.
- `dotnet/runtime#118109` / `#118087`: `.|\n` to any-set; `X|` to `X?`.
- `dotnet/runtime#112107`: lookahead anchors drive the start-position search; anchors factored out of alternations.
- `dotnet/runtime#118108`: packed single-string `SearchValues<string>`.
- `dotnet/runtime#106900`: 4-5 byte `SearchValues` shuffle path.
- `dotnet/runtime#110197`: about 30 comparer-accepting `MemoryExtensions` overloads.
- `dotnet/roslyn-analyzers#7547`: CA1874/CA1875.
