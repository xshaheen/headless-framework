### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HRESX001 | Headless.Resources.Generator | Error | Invalid JSON syntax or structure in resource catalog file
HRESX002 | Headless.Resources.Generator | Error | Missing neutral locale file for resource catalog group
HRESX003 | Headless.Resources.Generator | Warning | Missing translation key in localized sibling JSON file
HRESX004 | Headless.Resources.Generator | Warning | Orphan translation key in localized sibling JSON file
HRESX005 | Headless.Resources.Generator | Error | Placeholder mismatch between neutral and localized template
HRESX006 | Headless.Resources.Generator | Error | Invalid placeholder syntax or format specifier in template
HRESX007 | Headless.Resources.Generator | Warning | Empty or whitespace-only translation value
HRESX008 | Headless.Resources.Generator | Error | Parameter capture placeholder {@name} used outside errors section
HRESX009 | Headless.Resources.Generator | Error | Invalid CLDR plural entry in resource catalog
HRESX010 | Headless.Resources.Generator | Error | Duplicate wire code across resource catalogs or ErrorCodes classes
HRESX011 | Headless.Resources.Generator | Error | Colliding or invalid generated C# member or class name
HRESX012 | Headless.Resources.Generator | Warning | Inconsistent MSBuild metadata across sibling resource catalog files
HRESX013 | Headless.Resources.Generator | Error | Errors or messages section requires a reference to Headless.Primitives
HRESX014 | Headless.Resources.Generator | Error | Type marked with [GenerateErrorLocalizer] must be a non-static non-generic top-level partial class
HRESX015 | Headless.Resources.Generator | Error | [GenerateErrorLocalizer] requires a reference to Headless.Api.Abstractions
HRESX016 | Headless.Resources.Generator | Error | Error entry in the neutral catalog is not directly under a known kind
HRESX017 | Headless.Resources.Generator | Error | Error kind contains a group or another kind
HRESX018 | Headless.Resources.Generator | Error | Translation file repeats the kind level of the neutral catalog
HRESX019 | Headless.Resources.Generator | Error | Invalid or missing @<key> error parameter type declaration in resource catalog
HRESX020 | Headless.Resources.Generator | Warning | Missing CLDR cardinal plural category for locale in resource catalog
HRESX100 | Headless.Resources.Generator | Warning | Raw string literal passed as an error code instead of a catalog constant
HRESX101 | Headless.Resources.Generator | Warning | Text of a request's validation rule written in WithMessage instead of a catalog
