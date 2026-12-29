### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF1004  | Headless.Primitives.Generator | Error | A primitive must be declared directly in a namespace
HF1005  | Headless.Primitives.Generator | Error | A primitive must not be generic
HF1006  | Headless.Primitives.Generator | Error | IdPrefixAttribute can only be used on a primitive that wraps string directly
HF1007  | Headless.Primitives.Generator | Error | An ID prefix must be non-empty and contain no whitespace
HF1008  | Headless.Primitives.Generator | Error | An ID prefix must not equal or start with another ID's prefix

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF1003  | Headless.Primitives.Generator | Error | Removed: a declared parameterless constructor already conflicts with the generated one (CS0111)
HF1011  | Headless.Primitives.Generator | Error | Removed: a declared value constructor already conflicts with the generated one (CS0111)
HF1021  | Headless.Primitives.Generator | Warning | Removed: checking thrown exception types needs an analyzer over Validate bodies
