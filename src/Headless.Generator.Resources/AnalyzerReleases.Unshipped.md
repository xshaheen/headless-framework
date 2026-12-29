### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HRESX001 | Headless.Generator.Resources | Error | Invalid JSON syntax or structure in resource catalog file
HRESX002 | Headless.Generator.Resources | Error | Missing neutral locale file for resource catalog group
HRESX003 | Headless.Generator.Resources | Error | Missing translation key in localized sibling JSON file
HRESX004 | Headless.Generator.Resources | Warning | Orphan translation key in localized sibling JSON file
HRESX005 | Headless.Generator.Resources | Error | Placeholder mismatch between neutral and localized template
HRESX006 | Headless.Generator.Resources | Error | Invalid placeholder syntax or format specifier in template
HRESX007 | Headless.Generator.Resources | Warning | Empty or whitespace-only translation value
HRESX008 | Headless.Generator.Resources | Error | Parameter capture placeholder {@name} used outside errors section
HRESX009 | Headless.Generator.Resources | Error | Invalid CLDR plural entry in resource catalog
HRESX010 | Headless.Generator.Resources | Error | Duplicate wire code across resource catalogs or ErrorCodes classes
HRESX011 | Headless.Generator.Resources | Error | Colliding or invalid generated C# member or class name
HRESX012 | Headless.Generator.Resources | Warning | Inconsistent MSBuild metadata across sibling resource catalog files
HRESX013 | Headless.Generator.Resources | Error | Errors or messages section requires a reference to Headless.Primitives
HRESX014 | Headless.Generator.Resources | Error | Type marked with [GenerateErrorLocalizer] must be a non-static non-generic top-level partial class
HRESX015 | Headless.Generator.Resources | Error | [GenerateErrorLocalizer] requires a reference to Headless.Api.Abstractions
HRESX016 | Headless.Generator.Resources | Error | Error entry in the neutral catalog is not directly under a known kind
HRESX017 | Headless.Generator.Resources | Error | Error kind contains a group or another kind
HRESX018 | Headless.Generator.Resources | Error | Translation file repeats the kind level of the neutral catalog
HRESX100 | Headless.Generator.Resources | Warning | Raw string literal passed as an error code instead of a catalog constant
HRESX101 | Headless.Generator.Resources | Warning | Text of a request's validation rule written in WithMessage instead of a catalog
