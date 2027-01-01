# Emulation performance checks

`EmulationPerformanceTests` runs short, non-parallel cases in the regular test suite. Each checks completed work and a generous process-wide allocation limit. The regular run does not enforce wall-clock speed across different CI machines.

For a comparison, build both revisions in Release and run the test below once per revision on the same idle machine, with the same .NET runtime, CPU quota and power settings. Run from the repository root. Start a fresh VSTest process each time.

```powershell
$env:STOCKSHARP_PERF = '1'
dotnet test Tests/Tests.csproj -c Release --no-build --filter FullyQualifiedName~EmulationPerformanceTests --results-directory TestResults/before --logger "trx;LogFileName=perf.trx" -- RunConfiguration.TestSessionTimeout=480000
```

After rebuilding the candidate, set `$env:STOCKSHARP_PERF_BASELINE = (Resolve-Path 'TestResults/before/perf.trx').Path` and repeat the command with `TestResults/after`. Keep the two files separate. Clear both variables when done.

* Full mode warms up each case once and reports independent medians over five repeats. Find the `PERF` JSON records in the TRX. A comparison fails on a missing or incompatible reference, a throughput drop greater than 10%, or an increase in allocated bytes per item greater than 10%.
* Execution, CandleTimeFrame and QuoteChange count delivered ticks, finished candles and book snapshots. They include input construction and emulator processing. ProtectedSMA counts finished bars in a trading replay. RVI44x9 counts input bars.
* Grid and Genetic measure completed strategy replays per second over the same in-memory history. The suffix is the batch size. A missing replay fails the test, even if the remaining ones are fast.
* BytesPerItem includes allocations across all managed threads. PeakMiB samples the test host working set every 25 ms in full mode. It includes the runtime and previously committed pages and is reported for diagnosis only.
