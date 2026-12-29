## Release 0.12.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HF1000  | Headless.Primitives.Generator | Error | An exception was thrown by the PrimitiveGenerator generator
HF1001  | Headless.Primitives.Generator | Error | Primitive type must be a Numeric type, Date type or string type to use PrimitivesGenerator
HF1002  | Headless.Primitives.Generator | Error | Class must be partial to generate Empty constructor
HF1003  | Headless.Primitives.Generator | Error | Primitives Should not have non obsolete empty constructors
HF1011  | Headless.Primitives.Generator | Error | Primitives must not have a parameterized constructor to successfully generate members
HF1012  | Headless.Primitives.Generator | Error | SerializationFormatAttribute can only be used with Date types
HF1013  | Headless.Primitives.Generator | Error | SupportedOperationsAttribute can only be used with Operational Numeric types
HF1015  | Headless.Primitives.Generator | Warning | Type should be a value type
HF1016  | Headless.Primitives.Generator | Warning | Type should be a reference type
HF1021  | Headless.Primitives.Generator | Warning | InvalidPrimitiveValueException should be thrown in order to be converted to bad request
