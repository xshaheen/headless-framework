# Headless.Jobs.Dashboard

The Jobs module of the Headless dashboard: runs, cron jobs, functions, and live nodes of `Headless.Jobs`, with failures grouped by cause and live changes from every node.

## Why use this package

Operators see every job run and workflow in the same dashboard as the rest of the application: failed runs grouped by cause, each attempt's exception and node, workflow deadlines, end causes, compensation timelines, repair and forward retry actions, cron schedules with their next fires, and the schedule policies that restrict them. They can requeue, cancel, or delete one run or every run a filter matches. The module is embedded in the host and served by `Headless.Dashboard` under its base path and sign-in.

## Install

```bash
dotnet add package Headless.Jobs.Dashboard
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Jobs (Background Jobs) guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/jobs/operations.md#headlessjobsdashboard)
- [Dashboards guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/dashboards/jobs-module.md#jobs-module)
