### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF2001  | Headless.UnitOfWork.Analyzers | Info | Message sent outside the unit of work's transaction
HF2002  | Headless.UnitOfWork.Analyzers | Info | Job scheduled outside the unit of work's transaction
HF2003  | Headless.UnitOfWork.Analyzers | Info | Distributed lock taken independently of the unit of work
HF2004  | Headless.UnitOfWork.Analyzers | Info | Fenced lease changed outside the unit of work's transaction
HF2005  | Headless.UnitOfWork.Analyzers | Info | Idempotency record written outside the unit of work's transaction
HF2006  | Headless.UnitOfWork.Analyzers | Info | Unit of work begins on a context that may already track entities
HF2010  | Headless.UnitOfWork.Analyzers | Info | Permission, setting, or feature written outside the unit of work's transaction
HF2008  | Headless.UnitOfWork.Analyzers | Info | Job operation that always commits on its own called while a unit of work is open
