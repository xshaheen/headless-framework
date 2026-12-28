### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF2001  | Headless.UnitOfWork.Analyzers | Error | Message sent outside the unit of work's transaction
HF2002  | Headless.UnitOfWork.Analyzers | Error | Job scheduled outside the unit of work's transaction
HF2003  | Headless.UnitOfWork.Analyzers | Error | Distributed lock taken independently of the unit of work
HF2004  | Headless.UnitOfWork.Analyzers | Error | Fenced lease changed outside the unit of work's transaction
HF2005  | Headless.UnitOfWork.Analyzers | Error | Idempotency record written outside the unit of work's transaction
HF2006  | Headless.UnitOfWork.Analyzers | Warning | Unit of work begins on a context that may already track entities
HF2007  | Headless.UnitOfWork.Analyzers | Error | Email, SMS, push, or HTTP write sent inside a unit-of-work block
HF2008  | Headless.UnitOfWork.Analyzers | Error | Job operation that always commits on its own called while a unit of work is open
HF2009  | Headless.UnitOfWork.Analyzers | Error | Message or job enqueued after the unit-of-work block that it belongs to
HF2010  | Headless.UnitOfWork.Analyzers | Error | Permission, setting, or feature written outside the unit of work's transaction
