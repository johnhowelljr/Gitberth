# Gitberth test stats

Every full regression run of [Gitberth](https://github.com/johnhowelljr/Gitberth), with coverage, on the maintainer's own machine: how many tests each suite ran, passed, failed and skipped, and how much of the code they covered. Each run adds its row when it ends; the data is in [stats.json](stats.json).

## Latest run

**2026-12-22 14:09 UTC** · Gitberth 1.19.0 · took 1 h 54 min · **12 failed**

| Suite | Tests | Passed | Failed | Skipped | Time |
|---|--:|--:|--:|--:|--:|
| Unit tests (xUnit and bUnit) | 8,627 | 8,539 | 1 | 87 | 8 min |
| UI tests (Playwright for .NET) | 65 | 64 | 1 | 0 | 9 min |
| Tooling tests | 59 | 59 | 0 | 0 | 3 s |
| End-to-end scenarios | 354 | 346 | 8 | 0 | 51 min |
| App template smoke | 41 | 41 | 0 | 0 | 30 min |
| Screenshot suite | 95 | 93 | 2 | 0 | 17 min |
| **All** | **9,241** | **9,142** | **12** | 87 | 1 h 54 min |

Passed includes 2 flaky test(s): they failed once and passed on their second try.

| Coverage | Lines covered |
|---|--:|
| **All counted** | **94.86%** |
| C# | 94.90% |
| UI (.razor) | 94.50% |
| JS | 98.84% |
| Branches (all counted) | 84.62% |

Lines: 107,735 of 113,569 covered. All counted is Gitberth's hand-written C#, its UI components and its own JavaScript; generated code isn't counted.

## Over time

```mermaid
xychart-beta
    title "Line coverage, all counted (%)"
    x-axis ["Dec 6", "Dec 7", "Dec 15", "Dec 16", "Dec 19", "Dec 22"]
    y-axis "Percent" 94 --> 100
    line [99.84, 99.85, 98.11, 98.08, 97.43, 94.86]
```

```mermaid
xychart-beta
    title "Tests run"
    x-axis ["Dec 6", "Dec 7", "Dec 15", "Dec 16", "Dec 19", "Dec 22"]
    y-axis "Tests" 0 --> 10000
    bar [5774, 6099, 7589, 7673, 8514, 9241]
```

```mermaid
xychart-beta
    title "Tests failed"
    x-axis ["Dec 6", "Dec 7", "Dec 15", "Dec 16", "Dec 19", "Dec 22"]
    y-axis "Tests" 0 --> 15
    bar [0, 4, 1, 5, 4, 12]
```

## Every full run

Newest first.

| When (UTC) | Version | Tests | Passed | Failed | Flaky | Skipped | Coverage | C# | UI | JS | Branches | Regex | Took | Suites |
|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|
| 2026-12-22 14:09 | 1.19.0 | 9,241 | 9,142 | 12 | 2 | 87 | 94.86% | 94.90% | 94.50% | 98.84% | 84.62% | - | 1 h 54 min | every suite |
| 2026-12-19 13:28 | 1.18.0 | 8,514 | 8,423 | 4 | 1 | 87 | 97.43% | 97.20% | 98.17% | 99.15% | 87.14% | - | 1 h 35 min | every suite |
| 2026-12-16 15:53 | 1.16.0 | 7,673 | 7,581 | 5 | 1 | 87 | 98.08% | 97.94% | 98.48% | 99.15% | 87.53% | - | 1 h 38 min | every suite |
| 2026-12-15 10:31 | 1.14.0 | 7,589 | 7,501 | 1 | 2 | 87 | 98.11% | 97.95% | 98.59% | 99.36% | 87.60% | - | 1 h 29 min | every suite |
| 2026-12-07 02:18 | 1.12.3 | 6,099 | 6,064 | 4 | 2 | 31 | 99.85% | 99.83% | 99.93% | 99.75% | 88.68% | 81.95% | 1 h 26 min | every suite |
| 2026-12-06 19:08 | 1.12.3 | 5,774 | 5,743 | 0 | 0 | 31 | 99.84% | 99.82% | 99.92% | 99.75% | 88.50% | - | 47 min | unit, scenarios |

Numbers only: each run's failures, and the lines it didn't cover, are in its own report, which stays on the machine that ran it.
