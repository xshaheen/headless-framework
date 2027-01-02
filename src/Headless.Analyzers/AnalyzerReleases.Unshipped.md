### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HE004   | Headless.Analyzers | Warning | Endpoint handler returns a raw Result or Result<T>
HE008   | Headless.Analyzers | Warning | Middleware in an order that is never right
HF2001  | Headless.Analyzers | Warning | Message sent outside the unit of work's transaction
HF2002  | Headless.Analyzers | Warning | Job scheduled outside the unit of work's transaction
HF2003  | Headless.Analyzers | Warning | Distributed lock taken independently of the unit of work
HF2004  | Headless.Analyzers | Warning | Fenced lease changed outside the unit of work's transaction
HF2005  | Headless.Analyzers | Warning | Idempotency record written outside the unit of work's transaction
HF2006  | Headless.Analyzers | Warning | Unit of work begins on a context that may already track entities
HF2007  | Headless.Analyzers | Warning | Email, SMS, push, or HTTP write sent inside a unit-of-work block
HF2008  | Headless.Analyzers | Warning | Job operation that always commits on its own called while a unit of work is open
HF2009  | Headless.Analyzers | Warning | Message or job enqueued after the unit-of-work block that it belongs to
HF2010  | Headless.Analyzers | Warning | Permission, setting, or feature written outside the unit of work's transaction
HF3001  | Headless.Analyzers | Warning | Must-use value ignored
HF3003  | Headless.Analyzers | Warning | Unit-of-work block hides its failure
HF3005  | Headless.Analyzers | Error | Key declaration that always throws
HF3007  | Headless.Analyzers | Warning | Validation rule answered without its field
HF3008  | Headless.Analyzers | Warning | Error param not declared in the catalog
