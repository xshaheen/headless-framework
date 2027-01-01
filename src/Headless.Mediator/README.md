# Headless.Mediator

Requests with one handler each, validation on every send, and behaviors around them.

## Why use this package

Application code sends a typed request and one class answers it. The build registers every handler, so a new handler needs no registration and a missing or second one fails with a message that names it. Registered FluentValidation validators run on every send. A send with no behaviors and no validators allocates nothing. One duration metric covers every request, tagged with how it ended. The same code works in ASP.NET Core API hosts, background workers, message consumers, and console applications, and with ahead-of-time compilation.

## Install

```bash
dotnet add package Headless.Mediator
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Mediator guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/mediator.md#headlessmediator)
