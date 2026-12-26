### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HA001   | Headless.Modules.SourceGenerator | Error | A type of the project has the name of the generated module
HA002   | Headless.Modules.SourceGenerator | Warning | Constructor of a role class takes a type the build cannot resolve
HA003   | Headless.Modules.SourceGenerator | Error | Two handlers for one request in one project
HA004   | Headless.Modules.SourceGenerator | Error | Generic request handler, with nothing derived from it
HA005   | Headless.Modules.SourceGenerator | Error | Request handler, its request, or its response is inaccessible to generated code
HA006   | Headless.Modules.SourceGenerator | Error | Struct as a request or a request handler
HE001   | Headless.Modules.SourceGenerator | Error | Abstract type or interface as an endpoint group, with nothing derived from it
HE002   | Headless.Modules.SourceGenerator | Error | Generic endpoint group, with nothing derived from it
HE003   | Headless.Modules.SourceGenerator | Error | Endpoint group is inaccessible to generated code
HE005   | Headless.Modules.SourceGenerator | Error | Endpoint group runs the Map method of another type
