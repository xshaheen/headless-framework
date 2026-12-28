### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HA001   | Headless.Modules.SourceGenerator | Error | A type of the project has the name of the generated module
HA002   | Headless.Modules.SourceGenerator | Warning | Constructor of a role class takes a type the build cannot resolve
HA003   | Headless.Modules.SourceGenerator | Error | Two handlers for one request in one project
HA004   | Headless.Modules.SourceGenerator | Error | Generic request handler, with nothing derived from it
HA005   | Headless.Modules.SourceGenerator | Error | Request handler, its request, or its response is inaccessible to generated code
HA006   | Headless.Modules.SourceGenerator | Error | Struct as a request or a request handler
HA007   | Headless.Modules.SourceGenerator | Error | Unknown value of the property that turns the generated module on or off
HA008   | Headless.Modules.SourceGenerator | Warning | Domain event handler left out of the module, because its constructor takes the handler it implements
HA014   | Headless.Modules.SourceGenerator | Error | Generic domain event handler that is neither a base class nor a handler of every event
HA015   | Headless.Modules.SourceGenerator | Error | Domain event handler or its event is inaccessible to generated code
HA016   | Headless.Modules.SourceGenerator | Error | Struct as a domain event or a domain event handler
HA017   | Headless.Modules.SourceGenerator | Error | Domain event handler of an abstract class, an interface, or object, which never runs
HA018   | Headless.Modules.SourceGenerator | Warning | Class that a role class needs is not registered, and is not safe to register as scoped
HA019   | Headless.Modules.SourceGenerator | Warning | Request validator or definition provider that the module cannot register
HA020   | Headless.Modules.SourceGenerator | Error | Two projects of the host own one job, consumer, queue message, or request
HA021   | Headless.Modules.SourceGenerator | Error | Module of the host or of a reference that nobody adds
HA022   | Headless.Modules.SourceGenerator | Error | Request that a project of the host sends and no project handles
HA023   | Headless.Modules.SourceGenerator | Warning | Reference whose facts have a format this build does not read
HA024   | Headless.Modules.SourceGenerator | Warning | Host check exemption that exempts nothing, names an unknown check, or has no reason
HA030   | Headless.Modules.SourceGenerator | Error | Topic of an interface, an abstract class, or object
HA031   | Headless.Modules.SourceGenerator | Error | Two topics for one message type in one project
HA032   | Headless.Modules.SourceGenerator | Error | Topic field that generated code cannot use
HA033   | Headless.Modules.SourceGenerator | Error | Two different topics for one message type in two projects of the host
HA034   | Headless.Modules.SourceGenerator | Warning | Topic whose message no project of the host consumes
HA035   | Headless.Modules.SourceGenerator | Error | Consumer whose message has no topic in any project of the host
HE001   | Headless.Modules.SourceGenerator | Error | Abstract type or interface as an endpoint group, with nothing derived from it
HE002   | Headless.Modules.SourceGenerator | Error | Generic endpoint group, with nothing derived from it
HE003   | Headless.Modules.SourceGenerator | Error | Endpoint group is inaccessible to generated code
HE005   | Headless.Modules.SourceGenerator | Error | Endpoint group runs the Map method of another type
HF001   | Headless.Modules.SourceGenerator | Error | Job class should be public or internal
HF003   | Headless.Modules.SourceGenerator | Error | Invalid cron expression
HF004   | Headless.Modules.SourceGenerator | Error | Invalid job identity
HF005   | Headless.Modules.SourceGenerator | Error | Duplicate job identity
HF007   | Headless.Modules.SourceGenerator | Error | Abstract or generic job class
HF008   | Headless.Modules.SourceGenerator | Error | Nested job class
HF009   | Headless.Modules.SourceGenerator | Error | Job class does not implement IJob or IJob<TArgs>
HF011   | Headless.Modules.SourceGenerator | Error | Duplicate job argument type
HF012   | Headless.Modules.SourceGenerator | Error | Undefined JobPriority value on [Job]
HF013   | Headless.Modules.SourceGenerator | Error | Negative maximum concurrency on [Job]
HF014   | Headless.Modules.SourceGenerator | Error | Unknown Jobs middleware target identity
HF015   | Headless.Modules.SourceGenerator | Error | Duplicate Jobs middleware declaration
HF016   | Headless.Modules.SourceGenerator | Error | Class-level Jobs middleware is not on a [Job] class
HF017   | Headless.Modules.SourceGenerator | Error | Class-level Jobs middleware redundantly specifies Function
HF018   | Headless.Modules.SourceGenerator | Error | Assembly-level Function targets a job declared in the same assembly
HF019   | Headless.Modules.SourceGenerator | Error | Middleware type is inaccessible to generated registration code
HF020   | Headless.Modules.SourceGenerator | Error | Undefined missed-run policy on [Job]
HF021   | Headless.Modules.SourceGenerator | Error | Non-positive missed-run grace on [Job]
HF022   | Headless.Modules.SourceGenerator | Error | Undefined overlap policy on [Job]
HF023   | Headless.Modules.SourceGenerator | Error | Failure policy type cannot be constructed by generated code
HF024   | Headless.Modules.SourceGenerator | Error | Execution timeout on [Job] is negative or exceeds the maximum duration
HF025   | Headless.Modules.SourceGenerator | Error | Contract version on [Job] is empty, too long, or contains non-portable characters
HM001   | Headless.Modules.SourceGenerator | Error | Invalid consumer identity
HM002   | Headless.Modules.SourceGenerator | Error | Duplicate consumer identity
HM003   | Headless.Modules.SourceGenerator | Error | Consumer class implements none of IConsume<T>, IConsumeBatch<T>, or IRespond<TRequest, TResponse>
HM004   | Headless.Modules.SourceGenerator | Error | Second Queue consumer for one message
HM005   | Headless.Modules.SourceGenerator | Error | Failure policy type cannot be constructed by generated code
HM006   | Headless.Modules.SourceGenerator | Warning | IOnSubscriptionEstablished on a consumer that is not every-instance
HM007   | Headless.Modules.SourceGenerator | Error | Consumer class or message type is inaccessible to generated code
HM008   | Headless.Modules.SourceGenerator | Error | Abstract or generic consumer class
HM009   | Headless.Modules.SourceGenerator | Error | Consumer class declares both lane attributes
HM010   | Headless.Modules.SourceGenerator | Error | Failure policy on an every-instance consumer
HM011   | Headless.Modules.SourceGenerator | Error | Responder on the Bus lane
HM012   | Headless.Modules.SourceGenerator | Error | Consumer and responder for one message
HM013   | Headless.Modules.SourceGenerator | Error | One request answered with several response types
HM014   | Headless.Modules.SourceGenerator | Warning | Request expects a response type its responder does not answer with
HM015   | Headless.Modules.SourceGenerator | Error | Consumer class implements both IConsume<T> and IConsumeBatch<T>
