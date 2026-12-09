# MuseDesktop performance baseline

This is a repeatable baseline protocol, not a claim that measurements have been collected. Record results from a real Windows machine; do not compare measurements from different machines as if they were equivalent.

## Launch measurements from the app

The app now records one launch measurement at each launch. The record holds startup time, working set, private memory, and open tab count. The app writes the record to run.log as one line. The Diagnostics report shows the same line next to the log path. Read the values from run.log after a real Windows run. The baseline tool below sums the lines up. A cell stays "Not measured" until a real run gives a value.

## Launch summary from run.log

The baseline tool reads a run.log and sums up every launch line in it: how many launches, plus min, median, and max for startup time, working set, and private memory. The tool lives at `tools/BaselineTool`. It is a dev tool. It is not part of the shipped app.

Method: the summary below comes from the many-launch CI method. The workflow `.github/workflows/launch-baseline.yml` builds the tree and runs `scripts/Run-LaunchBaseline.ps1`. The driver starts the published app headless (`--smoke-test`) 10 times against one profile on the CI runner. Each start writes one launch measurement line to run.log. `tools/BaselineTool` then sums the lines up: the launch count, plus min, median, and max for startup time, working set, and private memory. The medians are the baseline values. The driver fails if a start breaks or writes no measurement line, so the count under the numbers is exact.

To fill this summary from a local run instead:

1. Run a Release build. Launch the app at least five times.
2. Find run.log. The Diagnostics report shows its path next to "Log:". The file rolls over to run.log.old at 1 MB; if both files exist, run the tool on each one.
3. Print the summary: `dotnet run --project tools/BaselineTool -- <path to run.log>`. The tool only prints. It writes nothing.
4. Write the summary into this doc only on purpose: add `--doc docs/PERFORMANCE_BASELINE.md` to the same command. The tool replaces only the block between the markers below.
5. Note the machine and run facts from the Test setup section with the numbers. The log line does not say cold or warm, so this summary covers all launches in the file. The cold and warm rows in the table below still need hand timing.

<!-- baseline-summary:start -->

Launches counted: 10

| Metric | Min | Median | Max |
| --- | ---: | ---: | ---: |
| Startup (ms) | 1797 | 2089 | 6949 |
| Working set (MB) | 165.2 | 167.4 | 171.3 |
| Private memory (MB) | 66.0 | 68.3 | 71.4 |

<!-- baseline-summary:end -->

Source: CI runner (windows-latest), 2026-12-09, run https://github.com/SeanShaffer88/MuseDesktop/actions/runs/48385301980 — ten headless launches against one profile on the CI runner. No retail-machine claim.

## Test setup

Record the MuseDesktop version/commit, Windows version, CPU, RAM, architecture, WebView2 Runtime version, display scale, and whether the run is cold (first launch after reboot) or warm. Use the same profile and network conditions for comparisons. Keep the app idle for two minutes before measuring steady-state memory.

## Measurements

| Scenario | Measurement | Result | Machine / run notes |
|---|---|---|---|
| Cold launch | Start to interactive Muse page | Not measured | |
| Warm launch | Start to interactive Muse page | Not measured | |
| Idle after two minutes | Private bytes / working set | Not measured | |
| Open Settings | Click to interactive window | Not measured | |
| Open Downloads with a typical history | Click to interactive window | Not measured | |
| Filter a 1,000-entry download history | Keystroke to visible results | Not measured | |
| Open Diagnostics | Click to first complete report | Not measured | |
| Profile-size scan | Elapsed time and files scanned | Not measured | |

## Static bottleneck review (unmeasured)

This is a source inspection, not a profile; ordering below is a list of measurement priorities, not a claim that the first item is the measured slowest path.

1. **WebView2 process startup and first navigation** — likely dominant to perceived launch because the app must create the runtime and load Muse over the network. Separate app startup milestones from WebView2/runtime/network time with WPR/WPA before changing startup behavior.
2. **Profile-folder size walk** — O(files + directories), potentially the largest local disk scan. The current code already runs UI-triggered scans on a worker and caches read-only summaries for 15 seconds; cache/quota/cleanup correctness depends on fresh measurements, so do not extend that cache without data.
3. **Downloads history open/search** — JSON history is capped at 1,000 rows; query/filter/sort is linearithmic and UI updates are debounced/virtualized. Profile disk read/deserialization separately from sorting and WPF item-container/render work before optimizing.
4. **Palette/history fuzzy search** — repeated scoring allocates temporary strings, but the browser history is capped at 50 entries per window and the palette corpus is bounded. Measure allocations and keystroke latency with representative open-window/provider counts before changing scoring semantics.
5. **Idle dispatcher work** — productivity timers do cheap state updates each second and schedule work less frequently; inspect WPR CPU wakeups first. Do not replace timers with a more complex scheduler without evidence.

No benchmark or profiler is installed in the current coding environment, and it cannot execute this Windows WPF/WebView2 application. The codebase's existing performance changes (background folder scans, short-lived size cache, debounced/virtualized lists, event-driven download refresh, and asynchronous hash/support-bundle work) are visible in source, but no before/after measurements exist here. Any claimed impact must wait for the procedure below on the same Windows device.

## Procedure

1. Use a Release build and note whether WebView2 is already warm.
2. For launch timing, capture at least five cold and five warm runs; report median and slowest result, not only the best run.
3. Use the built-in Diagnostics startup timings and memory facts where available. Use Windows Performance Recorder/Analyzer or an equivalent profiler for CPU and disk attribution; do not infer a bottleneck from wall-clock time alone.
4. Populate representative test data (including the maximum supported download history) in a disposable profile. Do not use real conversation contents in a public report.
5. Attach results to a change or release note when a performance optimization is claimed. Treat a regression as actionable when it is repeatable on the same machine and exceeds the previous median by 10% or 100 ms, whichever is larger.

## Interpretation

No target values are recorded yet. First establish a baseline on the maintainer's Windows machine, then set explicit budgets from observed user-impacting behavior. This document must not be marked complete until a real-device run is recorded.
