### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF1004  | Headless.Generator.Primitives | Error | A primitive must be declared directly in a namespace
HF1005  | Headless.Generator.Primitives | Error | A primitive must not be generic
HF1006  | Headless.Generator.Primitives | Error | IdPrefixAttribute can only be used on a primitive that wraps string directly
HF1007  | Headless.Generator.Primitives | Error | An ID prefix must be non-empty and contain no whitespace
HF1008  | Headless.Generator.Primitives | Error | An ID prefix must not equal or start with another ID's prefix

### Removed Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF1003  | Headless.Generator.Primitives | Error | Removed: a declared parameterless constructor already conflicts with the generated one (CS0111)
HF1011  | Headless.Generator.Primitives | Error | Removed: a declared value constructor already conflicts with the generated one (CS0111)
HF1021  | Headless.Generator.Primitives | Warning | Removed: checking thrown exception types needs an analyzer over Validate bodies
