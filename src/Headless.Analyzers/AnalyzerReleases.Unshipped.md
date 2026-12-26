### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HE004   | Headless.Analyzers | Error | Endpoint handler returns a raw Result or Result<T>
HF3001  | Headless.Analyzers | Error | Result ignored
HF3002  | Headless.Analyzers | Error | Email, SMS, or push send outcome ignored
HF3003  | Headless.Analyzers | Error | Unit-of-work block hides its failure
HF3004  | Headless.Analyzers | Error | Literal cache key or lock resource
HF3005  | Headless.Analyzers | Error | Key declaration that always throws
HF3006  | Headless.Analyzers | Error | Typed key declared outside a static readonly field
HE006   | Headless.Analyzers | Error | Endpoint group mapped by a direct call to its Map method
HE007   | Headless.Analyzers | Error | Endpoint group mapped by name under a condition and mapped anyway without it
HE008   | Headless.Analyzers | Error | Middleware in an order that is never right
HF3007  | Headless.Analyzers | Error | Validation rule answered without its field
