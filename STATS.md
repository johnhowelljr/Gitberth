# Gitberth test stats

Every full regression run of [Gitberth](https://github.com/johnhowelljr/Gitberth), with coverage, on the maintainer's own machine: how many tests each suite ran, passed, failed and skipped, and how much of the code they covered. Each run adds its row when it ends; the data is in [stats.json](stats.json).

## Latest run

**2026-12-07 02:18 UTC** · Gitberth 1.12.3 · took 1 h 26 min · **4 failed**

| Suite | Tests | Passed | Failed | Skipped | Time |
|---|--:|--:|--:|--:|--:|
| Unit tests (xUnit and bUnit) | 5,534 | 5,503 | 0 | 31 | 3 min |
| UI tests (Playwright for .NET) | 55 | 52 | 3 | 0 | 13 min |
| Tooling tests | 59 | 59 | 0 | 0 | 3 s |
| End-to-end scenarios | 320 | 320 | 0 | 0 | 42 min |
| App template smoke | 41 | 41 | 0 | 0 | 17 min |
| Screenshot suite | 90 | 89 | 1 | 0 | 15 min |
| **All** | **6,099** | **6,064** | **4** | 31 | 1 h 26 min |

Passed includes 2 flaky test(s): they failed once and passed on their second try.

| Coverage | Lines covered |
|---|--:|
| **All counted** | **99.85%** |
| C# | 99.83% |
| UI (.razor) | 99.93% |
| JS | 99.75% |
| Branches (all counted) | 88.68% |
| Regular expressions | 81.95% |
| Regular expressions, branches | 74.88% |

Lines: 73,765 of 73,873 covered. All counted is Gitberth's hand-written C#, its UI components and its own JavaScript; generated code isn't counted.
The regular expressions are measured on their own: each of Gitberth's 415 patterns is compiled by .NET into code of its own, and that code shows which parts of the pattern the tests took. 44 of them are fully covered; 59 have tables of cases of their own, which test the pattern itself.

## Over time

```mermaid
xychart-beta
    title "Line coverage, all counted (%)"
    x-axis ["Dec 6", "Dec 7"]
    y-axis "Percent" 99 --> 100
    line [99.84, 99.85]
```

```mermaid
xychart-beta
    title "Tests run"
    x-axis ["Dec 6", "Dec 7"]
    y-axis "Tests" 0 --> 8000
    bar [5774, 6099]
```

```mermaid
xychart-beta
    title "Tests failed"
    x-axis ["Dec 6", "Dec 7"]
    y-axis "Tests" 0 --> 5
    bar [0, 4]
```

## Every full run

Newest first.

| When (UTC) | Version | Tests | Passed | Failed | Flaky | Skipped | Coverage | C# | UI | JS | Branches | Regex | Took | Suites |
|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|
| 2026-12-07 02:18 | 1.12.3 | 6,099 | 6,064 | 4 | 2 | 31 | 99.85% | 99.83% | 99.93% | 99.75% | 88.68% | 81.95% | 1 h 26 min | every suite |
| 2026-12-06 19:08 | 1.12.3 | 5,774 | 5,743 | 0 | 0 | 31 | 99.84% | 99.82% | 99.92% | 99.75% | 88.50% | - | 47 min | unit, scenarios |

Numbers only: each run's failures, and the lines it didn't cover, are in its own report, which stays on the machine that ran it.
