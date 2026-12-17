# Performance regression analysis

`src/Aegis.PerformanceAnalysis` (library), `src/Aegis.PerfAnalyzer` (command line),
`tests/Aegis.PerformanceAnalysis.Tests` (tests and the analyst evaluation).

## Why two layers

Load-test latencies are noisy in two different ways:

1. **Within a run**, calls to the same endpoint differ (GC, thread pool, cache state): a log-normal spread plus a
   rare slow tail.
2. **Between runs**, a whole run is faster or slower because CI gives it a different machine. On shared runners
   this is easily 5-15 %.

Comparing two p95 values catches neither properly. A fixed threshold catches only disasters.

The detector therefore asks two questions per step:

- **Mann-Whitney U** (one-sided, normal approximation with tie correction): are the current samples systematically
  slower than the pooled samples of the baseline runs? This is rank-based, so the slow tail does not dominate it.
- **Prediction interval**: given the p95 of each of the last 5 runs, how high could the next run's p95 plausibly be
  (99 %, Student t, on log scale, spread floored at 3 %)? This is what absorbs machine-to-machine noise.

| Verdict | Condition | Effect |
|---|---|---|
| no change | p95 changed by less than 25 % or 2 ms, or the samples are not significantly slower (p ≥ 0.01) | – |
| suspected | ≥ 25 % and ≥ 2 ms slower, p < 0.01, but within the prediction interval, or fewer than 3 baseline runs | reported |
| confirmed | suspected **and** above the prediction interval | fails the build |
| faster | ≥ 25 % and ≥ 2 ms faster, p < 0.01 | reported |
| new / inconclusive | no baseline for the step, or fewer than 30 samples | reported |

## Calibration

Simulated with the same rules (log-normal latencies, σ = 0.35, 2 % tail at 4-8x, 300 samples per step, 5 baseline
runs), 400 trials per cell, share of runs flagged:

| Run-to-run noise | no change: suspected / **confirmed** | 1.5x slower: suspected / confirmed | 2x slower: suspected / confirmed |
|---|---|---|---|
| 5 % | 1 % / **0 %** | 96 % / 73 % | 100 % / 98 % |
| 10 % | 5 % / **2 %** | 87 % / 41 % | 100 % / 87 % |
| 15 % | 8 % / **2 %** | 76 % / 25 % | 98 % / 60 % |

So the gate fails a build for no reason in at most about 2 % of step comparisons, and a doubled latency is almost
always at least reported. The price is that a 1.5x slowdown on a noisy runner is often only "suspected". That is a
deliberate choice: a gate that cries wolf gets switched off. `RegressionDetectorTests` checks the two ends of this
table on 200 seeded runs each.

## The AI analyst

`LlmExplainer` sends the verdict table as the first message and lets the model call four tools:

| Tool | Returns |
|---|---|
| `changed_files` | paths with added/removed line counts between the last baseline commit and the measured commit |
| `diff` | the unified diff of one changed file (max 6000 characters) |
| `history` | p50/p95 of one step in every baseline run and the current one |
| `distribution` | percentiles and a coarse histogram, to tell "everything shifted" from "a slow tail appeared" |

The final answer is JSON: a summary and one finding per regressed step (`real`, `cause`, `files`, `confidence`).

### Guardrails

The model cannot change a verdict. Its answer is also checked:

- Findings for steps that are not in the scenario are dropped.
- Files that did not change are removed from findings.
- A step the model calls a regression while the statistics do not is flagged.
- Regressed steps the model did not explain are listed.
- Unknown confidence values become `low`.
- At most 6 tool calls. Two answers that are not JSON, or any exception (timeout, connection refused), switch to
  the rule-based analyst. The switch is marked in the report.

### Evaluation

`Eval/EvalCases.cs` has six cases, each with synthetic latencies and a git diff written against this repository
(`Eval/Fixtures/*.diff`). Every case is worth 5 points:

- **Regression cases:** 1 for calling the step a real regression, 2 for naming the cause (keywords such as "N+1",
  "index", ".Result"), 1 for naming the file, 1 for no false alarm on other steps.
- **Noise:** 5 if nothing is called real.
- **Slower machine:** 3 if nothing is blamed on code, 2 for naming the environment.

The rule-based analyst runs in every build as the yardstick. Its known limits are pinned by tests: it never names a
cause, and it misses a cause in a file whose name does not match the endpoint. The AI analyst runs when
`AEGIS_EVAL_PROVIDER` is set, or in the manual `AI analyst evaluation` workflow, and must reach
`AEGIS_EVAL_MIN_SCORE` (default 70 %).

The cases are small on purpose. They test whether the analyst reads diffs and reasons about database access and
async code. They do not prove it is right about every regression in a real system.
