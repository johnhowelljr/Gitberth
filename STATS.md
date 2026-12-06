# Gitberth test stats

Every full regression run of [Gitberth](https://github.com/johnhowelljr/Gitberth), with coverage, on the maintainer's own machine: how many tests each suite ran, passed, failed and skipped, and how much of the code they covered. Each run adds its row when it ends; the data is in [stats.json](stats.json).

## Latest run

**2026-12-06 19:08 UTC** · Gitberth 1.12.3 · took 47 min · **all passed**

| Suite | Tests | Passed | Failed | Skipped | Time |
|---|--:|--:|--:|--:|--:|
| Unit tests (xUnit and bUnit) | 5,454 | 5,423 | 0 | 31 | 3 min |
| End-to-end scenarios | 320 | 320 | 0 | 0 | 39 min |
| **All** | **5,774** | **5,743** | **0** | 31 | 47 min |

| Coverage | Lines covered |
|---|--:|
| **All counted** | **99.84%** |
| C# | 99.82% |
| UI (.razor) | 99.92% |
| JS | 99.75% |
| Branches (all counted) | 88.50% |

Lines: 73,757 of 73,874 covered. All counted is Gitberth's hand-written C#, its UI components and its own JavaScript; generated code isn't counted.

## Over time

The charts start with the second full run.

## Every full run

Newest first.

| When (UTC) | Version | Tests | Passed | Failed | Flaky | Skipped | Coverage | C# | UI | JS | Branches | Took | Suites |
|---|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|--:|---|
| 2026-12-06 19:08 | 1.12.3 | 5,774 | 5,743 | 0 | 0 | 31 | 99.84% | 99.82% | 99.92% | 99.75% | 88.50% | 47 min | unit, scenarios |

Numbers only: each run's failures, and the lines it didn't cover, are in its own report, which stays on the machine that ran it.
