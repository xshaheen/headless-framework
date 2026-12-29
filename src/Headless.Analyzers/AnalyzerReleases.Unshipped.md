### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HE004   | Headless.Analyzers | Error | Endpoint handler returns a raw Result or Result<T>
HE006   | Headless.Analyzers | Error | Endpoint group mapped by a direct call to its Map method
HE008   | Headless.Analyzers | Error | Middleware in an order that is never right
HF2001  | Headless.Analyzers | Error | Message sent outside the unit of work's transaction
HF2002  | Headless.Analyzers | Error | Job scheduled outside the unit of work's transaction
HF2003  | Headless.Analyzers | Error | Distributed lock taken independently of the unit of work
HF2004  | Headless.Analyzers | Error | Fenced lease changed outside the unit of work's transaction
HF2005  | Headless.Analyzers | Error | Idempotency record written outside the unit of work's transaction
HF2006  | Headless.Analyzers | Warning | Unit of work begins on a context that may already track entities
HF2007  | Headless.Analyzers | Error | Email, SMS, push, or HTTP write sent inside a unit-of-work block
HF2008  | Headless.Analyzers | Error | Job operation that always commits on its own called while a unit of work is open
HF2009  | Headless.Analyzers | Error | Message or job enqueued after the unit-of-work block that it belongs to
HF2010  | Headless.Analyzers | Error | Permission, setting, or feature written outside the unit of work's transaction
HF3001  | Headless.Analyzers | Error | Must-use value ignored
HF3003  | Headless.Analyzers | Error | Unit-of-work block hides its failure
HF3004  | Headless.Analyzers | Error | Literal cache key or lock resource
HF3005  | Headless.Analyzers | Error | Key declaration that always throws
HF3006  | Headless.Analyzers | Error | Typed key declared outside a static readonly field
HF3007  | Headless.Analyzers | Error | Validation rule answered without its field
