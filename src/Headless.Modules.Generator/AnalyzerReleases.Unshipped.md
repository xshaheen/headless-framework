### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
HA001   | Headless.Modules.Generator | Error | A type of the project has the name of the generated module
HA002   | Headless.Modules.Generator | Warning | Constructor of a role class takes a type the build cannot resolve
HA003   | Headless.Modules.Generator | Error | Two handlers for one request in one project
HA004   | Headless.Modules.Generator | Error | Generic request handler, with nothing derived from it
HA005   | Headless.Modules.Generator | Error | Request handler, its request, or its response is inaccessible to generated code
HA006   | Headless.Modules.Generator | Error | Struct as a request or a request handler
HA007   | Headless.Modules.Generator | Error | Unknown value of the property that turns the generated module on or off
HA008   | Headless.Modules.Generator | Warning | Domain event handler left out of the module, because its constructor takes the handler it implements
HA014   | Headless.Modules.Generator | Error | Generic domain event handler that is neither a base class nor a handler of every event
HA015   | Headless.Modules.Generator | Error | Domain event handler or its event is inaccessible to generated code
HA016   | Headless.Modules.Generator | Error | Struct as a domain event or a domain event handler
HA017   | Headless.Modules.Generator | Error | Domain event handler of an abstract class, an interface, or object, which never runs
HA019   | Headless.Modules.Generator | Warning | Request validator or definition provider that the module cannot register
HA020   | Headless.Modules.Generator | Error | Two projects of the host own one job, consumer, queue message, or request
HA021   | Headless.Modules.Generator | Error | Module of the host or of a reference that nobody adds
HA022   | Headless.Modules.Generator | Error | Request that a project of the host sends and no project handles
HA023   | Headless.Modules.Generator | Warning | Reference whose facts have a format this build does not read
HA024   | Headless.Modules.Generator | Warning | Host check exemption that exempts nothing, names an unknown check, or has no reason
HA030   | Headless.Modules.Generator | Error | Topic of an interface, an abstract class, or object
HA031   | Headless.Modules.Generator | Error | Two topics for one message type in one project
HA032   | Headless.Modules.Generator | Error | Topic field that generated code cannot use
HA033   | Headless.Modules.Generator | Error | Two different topics for one message type in two projects of the host
HA034   | Headless.Modules.Generator | Warning | Topic whose message no project of the host consumes
HA035   | Headless.Modules.Generator | Error | Consumer whose message has no topic in any project of the host
HE001   | Headless.Modules.Generator | Error | Abstract type or interface as an endpoint group, with nothing derived from it
HE002   | Headless.Modules.Generator | Error | Generic endpoint group, with nothing derived from it
HE003   | Headless.Modules.Generator | Error | Endpoint group is inaccessible to generated code
HE005   | Headless.Modules.Generator | Error | Endpoint group runs the Map method of another type
HF001   | Headless.Modules.Generator | Error | Job class should be public or internal
HF003   | Headless.Modules.Generator | Error | Invalid cron expression
HF004   | Headless.Modules.Generator | Error | Invalid job identity
HF005   | Headless.Modules.Generator | Error | Duplicate job identity
HF007   | Headless.Modules.Generator | Error | Abstract or generic job class
HF008   | Headless.Modules.Generator | Error | Nested job class
HF009   | Headless.Modules.Generator | Error | Job class does not implement IJob or IJob<TArgs>
HF011   | Headless.Modules.Generator | Error | Duplicate job argument type
HF012   | Headless.Modules.Generator | Error | Undefined JobPriority value on [Job]
HF013   | Headless.Modules.Generator | Error | Negative maximum concurrency on [Job]
HF014   | Headless.Modules.Generator | Error | Unknown Jobs middleware target identity
HF015   | Headless.Modules.Generator | Error | Duplicate Jobs middleware declaration
HF016   | Headless.Modules.Generator | Error | Class-level Jobs middleware is not on a [Job] class
HF017   | Headless.Modules.Generator | Error | Class-level Jobs middleware redundantly specifies Function
HF018   | Headless.Modules.Generator | Error | Assembly-level Function targets a job declared in the same assembly
HF019   | Headless.Modules.Generator | Error | Middleware type is inaccessible to generated registration code
HF020   | Headless.Modules.Generator | Error | Undefined missed-run policy on [Job]
HF021   | Headless.Modules.Generator | Error | Non-positive missed-run grace on [Job]
HF022   | Headless.Modules.Generator | Error | Undefined overlap policy on [Job]
HF023   | Headless.Modules.Generator | Error | Failure policy type cannot be constructed by generated code
HF024   | Headless.Modules.Generator | Error | Execution timeout on [Job] is negative or exceeds the maximum duration
HF025   | Headless.Modules.Generator | Error | Contract version on [Job] is empty, too long, or contains non-portable characters
HM001   | Headless.Modules.Generator | Error | Invalid consumer identity
HM002   | Headless.Modules.Generator | Error | Duplicate consumer identity
HM003   | Headless.Modules.Generator | Error | Consumer class implements none of IConsume<T>, IConsumeBatch<T>, or IRespond<TRequest, TResponse>
HM004   | Headless.Modules.Generator | Error | Second Queue consumer for one message
HM005   | Headless.Modules.Generator | Error | Failure policy type cannot be constructed by generated code
HM006   | Headless.Modules.Generator | Warning | IOnSubscriptionEstablished on a consumer that is not every-instance
HM007   | Headless.Modules.Generator | Error | Consumer class or message type is inaccessible to generated code
HM008   | Headless.Modules.Generator | Error | Abstract or generic consumer class
HM009   | Headless.Modules.Generator | Error | Consumer class declares both lane attributes
HM010   | Headless.Modules.Generator | Error | Failure policy on an every-instance consumer
HM011   | Headless.Modules.Generator | Error | Responder on the Bus lane
HM012   | Headless.Modules.Generator | Error | Consumer and responder for one message
HM013   | Headless.Modules.Generator | Error | One request answered with several response types
HM014   | Headless.Modules.Generator | Warning | Request expects a response type its responder does not answer with
HM015   | Headless.Modules.Generator | Error | Consumer class implements both IConsume<T> and IConsumeBatch<T>
