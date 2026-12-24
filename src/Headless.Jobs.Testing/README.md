# Headless.Jobs.Testing

In-process workflow test harness for Headless Jobs running the real in-memory scheduler with a controllable clock, step stubs, and invocation counts.

## Why use this package

Test workflow wiring, typed step results, exclusive decider steps and path pruning, external waits and signals (via `harness.Scheduler.SignalAsync` and `AdvanceClockAsync`), workflow deadlines, saga compensation (crash scripts around arming/effects, undo order assertions, operator repair and forward retry commands, and dispatch grace sweeps), fan-out branch aggregation, checkpoints, retries, and crash recovery deterministically in memory without external infrastructure or wall-clock waits. Stubs replace only the step invocation inside a real attempt and receive the real `JobContext`.

## Install

```bash
dotnet add package Headless.Jobs.Testing
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs testing guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/testing.md#headlessjobstesting)
