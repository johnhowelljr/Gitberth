# Gitberth test stats

Every full regression run of [Gitberth](https://github.com/johnhowelljr/Gitberth), with coverage, on the maintainer's own machine: how many tests each suite ran, passed, failed and skipped, and how much of the code they covered. Each run adds its row when it ends; the data is in [stats.json](stats.json).

## Latest run

**2026-12-15 10:31 UTC** · Gitberth 1.14.0 · took 1 h 29 min · **1 failed**

| Suite | Tests | Passed | Failed | Skipped | Time |
|---|--:|--:|--:|--:|--:|
| Unit tests (xUnit and bUnit) | 7,013 | 6,925 | 1 | 87 | 5 min |
| UI tests (Playwright for .NET) | 59 | 59 | 0 | 0 | 8 min |
| Tooling tests | 59 | 59 | 0 | 0 | 3 s |
| End-to-end scenarios | 326 | 326 | 0 | 0 | 46 min |
| App template smoke | 41 | 41 | 0 | 0 | 18 min |
| Screenshot suite | 91 | 91 | 0 | 0 | 15 min |
| **All** | **7,589** | **7,501** | **1** | 87 | 1 h 29 min |

Passed includes 2 flaky test(s): they failed once and passed on their second try.

| Coverage | Lines covered |
|---|--:|
| **All counted** | **98.11%** |
| C# | 97.95% |
| UI (.razor) | 98.59% |
| JS | 99.36% |
| Branches (all counted) | 87.60% |

Lines: 85,309 of 86,951 covered. All counted is Gitberth's hand-written C#, its UI components and its own JavaScript; generated code isn't counted.

## Over time

```mermaid
xychart-beta
    title "Line coverage, all counted (%)"
    x-axis ["Dec 6", "Dec 7", "Dec 15"]
    y-axis "Percent" 97 --> 100
    line [99.84, 99.85, 98.11]
```

```mermaid
xychart-beta
    title "Tests run"
    x-axis ["Dec 6", "Dec 7", "Dec 15"]
    y-axis "Tests" 0 --> 8000
    bar [5774, 6099, 7589]
```

```mermaid
xychart-beta
    title "Tests failed"
    x-axis ["Dec 6", "Dec 7", "Dec 15"]
    y-axis "Tests" 0 --> 5
    bar [0, 4, 1]
```

## Every full run

Newest first.

| When (UTC) | Version | Tests | Passed | Failed | Flaky | Skipped | Coverage | C# | UI | JS | Branches | Regex | Took | Suites |
|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|
| 2026-12-15 10:31 | 1.14.0 | 7,589 | 7,501 | 1 | 2 | 87 | 98.11% | 97.95% | 98.59% | 99.36% | 87.60% | - | 1 h 29 min | every suite |
| 2026-12-07 02:18 | 1.12.3 | 6,099 | 6,064 | 4 | 2 | 31 | 99.85% | 99.83% | 99.93% | 99.75% | 88.68% | 81.95% | 1 h 26 min | every suite |
| 2026-12-06 19:08 | 1.12.3 | 5,774 | 5,743 | 0 | 0 | 31 | 99.84% | 99.82% | 99.92% | 99.75% | 88.50% | - | 47 min | unit, scenarios |

Numbers only: each run's failures, and the lines it didn't cover, are in its own report, which stays on the machine that ran it.
