// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs.Internal;
using Headless.Sql;

namespace Headless.Jobs;

/// <summary>
/// The table, column, index, and constraint identifiers of the job store. Every identifier follows the dialect's
/// naming, and every column property is already quoted for use in a statement.
/// </summary>
internal sealed class JobsRelationalTables
{
    public JobsRelationalTables(ISqlDialect dialect, string schema, int? commandTimeoutSeconds = null)
    {
        Dialect = dialect;
        Schema = schema;
        Engine = dialect.ConnectionType.Name switch
        {
            "NpgsqlConnection" => JobsSqlEngine.PostgreSql,
            "SqlConnection" => JobsSqlEngine.SqlServer,
            "SqliteConnection" => JobsSqlEngine.Sqlite,
            var other => throw new NotSupportedException($"The Jobs store does not support '{other}' connections."),
        };
        TimeJobs = new(dialect, schema);
        CronJobs = new(dialect, schema);
        CronJobOccurrences = new(dialect, schema);
        IdempotencyReservations = new(dialect, schema);
        TimeJobAttempts = new(dialect, schema, "TimeJobAttempts", "TimeJobs");
        CronJobOccurrenceAttempts = new(dialect, schema, "CronJobOccurrenceAttempts", "CronJobOccurrences");
        WorkflowInstances = new(dialect, schema);
        JobValues = new(dialect, schema);
        SignalKeys = new(dialect, schema);
        SignalQuotaBuckets = new(dialect, schema);
        CompensationDescriptors = new(dialect, schema);
        WorkflowEvents = new(dialect, schema);
        SchedulePolicies = new(dialect, schema);
        TimeJobLeases = _LeaseTable(dialect, schema, TimeJobs.TableName, commandTimeoutSeconds);
        CronOccurrenceLeases = _LeaseTable(dialect, schema, CronJobOccurrences.TableName, commandTimeoutSeconds);
    }

    public ISqlDialect Dialect { get; }

    public string Schema { get; }

    public JobsSqlEngine Engine { get; }

    public bool IsPostgreSql => Engine == JobsSqlEngine.PostgreSql;

    public bool IsSqlServer => Engine == JobsSqlEngine.SqlServer;

    public bool IsSqlite => Engine == JobsSqlEngine.Sqlite;

    public TimeJobsTable TimeJobs { get; }

    public CronJobsTable CronJobs { get; }

    public CronJobOccurrencesTable CronJobOccurrences { get; }

    public IdempotencyReservationsTable IdempotencyReservations { get; }

    public JobAttemptsTable TimeJobAttempts { get; }

    public JobAttemptsTable CronJobOccurrenceAttempts { get; }

    public WorkflowInstancesTable WorkflowInstances { get; }

    public JobValuesTable JobValues { get; }

    public JobSignalKeysTable SignalKeys { get; }

    public JobSignalQuotaBucketsTable SignalQuotaBuckets { get; }

    public JobCompensationDescriptorsTable CompensationDescriptors { get; }

    public JobWorkflowEventsTable WorkflowEvents { get; }

    public SchedulePoliciesTable SchedulePolicies { get; }

    /// <summary>The boolean literal for true: only PostgreSQL has one.</summary>
    public string True => Engine is JobsSqlEngine.PostgreSql ? "TRUE" : "1";

    /// <summary>The boolean literal for false.</summary>
    public string False => Engine is JobsSqlEngine.PostgreSql ? "FALSE" : "0";

    public FencedRowTable<Guid> TimeJobLeases { get; }

    public FencedRowTable<Guid> CronOccurrenceLeases { get; }

    public IReadOnlyList<JobsTable> All =>
        [
            TimeJobs,
            CronJobs,
            CronJobOccurrences,
            IdempotencyReservations,
            TimeJobAttempts,
            CronJobOccurrenceAttempts,
            WorkflowInstances,
            JobValues,
            SignalKeys,
            SignalQuotaBuckets,
            CompensationDescriptors,
            WorkflowEvents,
            SchedulePolicies,
        ];

    private static FencedRowTable<Guid> _LeaseTable(
        ISqlDialect dialect,
        string schema,
        string table,
        int? commandTimeoutSeconds
    )
    {
        return FencedRowTable<Guid>.Create(
            dialect,
            schema,
            table,
            FencedRowKey<Guid>.Scalar(dialect.Name("Id"), SqlColumnType.Guid),
            new FencedRowColumns
            {
                Generation = dialect.Name("LeaseGeneration"),
                State = dialect.Name("LeaseState"),
                ExpiresAt = dialect.Name("LeaseExpiresAt"),
                Holder = dialect.Name("LeaseHolder"),
                TakeoverCount = dialect.Name("LeaseTakeoverCount"),
            },
            holderMaxLength: FencingFieldLimits.HolderMaxLength,
            commandTimeoutSeconds: commandTimeoutSeconds
        );
    }
}

/// <summary>One table of the job store.</summary>
internal abstract class JobsTable
{
    private readonly ISqlDialect _dialect;
    private readonly string _schema;
    private readonly List<string> _columns = [];
    private readonly List<string> _columnNames = [];
    private readonly List<string> _constraintNames = [];

    protected JobsTable(ISqlDialect dialect, string schema, string pascalName)
    {
        _dialect = dialect;
        _schema = schema;
        TableName = dialect.Name(pascalName);
        Sql = dialect.Qualify(schema, TableName);
        PrimaryKey = Constraint("PK");
    }

    /// <summary>The unquoted, unqualified table name.</summary>
    public string TableName { get; }

    /// <summary>The quoted, schema-qualified table name.</summary>
    public string Sql { get; }

    public string PrimaryKey { get; }

    /// <summary>The quoted columns, in the order rows are read and inserted.</summary>
    public IReadOnlyList<string> Columns => _columns;

    public string ColumnList => field ??= string.Join(", ", _columns);

    /// <summary>The unquoted column names, in the order of <see cref="Columns" />.</summary>
    public IReadOnlyList<string> ColumnNames => _columnNames;

    /// <summary>The primary key, index, and constraint names.</summary>
    public IReadOnlyList<string> ConstraintNames => _constraintNames;

    /// <summary>The quoted columns, each prefixed with <paramref name="alias" />.</summary>
    public string ColumnsOf(string alias)
    {
        return string.Join(", ", _columns.Select(column => alias + "." + column));
    }

    /// <summary>
    /// The quoted identifier DDL creates an index or constraint under. SQLite index names are global to the file, so
    /// they carry the schema prefix the tables carry.
    /// </summary>
    public string Identifier(string constraintName)
    {
        return string.Equals(_dialect.ConnectionType.Name, "SqliteConnection", StringComparison.Ordinal)
            ? _dialect.Qualify(_schema, constraintName)
            : _dialect.Quote(constraintName);
    }

    protected string Column(string pascalName)
    {
        var name = _dialect.Name(pascalName);
        var quoted = _dialect.Quote(name);
        _columnNames.Add(name);
        _columns.Add(quoted);

        return quoted;
    }

    protected string Index(params ReadOnlySpan<string> pascalParts)
    {
        return Constraint("IX", pascalParts);
    }

    protected string Constraint(string pascalPrefix, params ReadOnlySpan<string> pascalParts)
    {
        var name = _dialect.Name(pascalPrefix) + "_" + TableName;

        foreach (var part in pascalParts)
        {
            name += "_" + _dialect.Name(part);
        }

        _constraintNames.Add(name);

        return name;
    }
}

/// <summary>The columns a claim, renewal, or settlement reads on a table whose rows are leased.</summary>
internal interface IJobsLeasedTable
{
    string Sql { get; }

    string PrimaryKey { get; }

    string Id { get; }

    string Status { get; }

    string ChangedAt { get; }

    string LeaseGeneration { get; }

    string LeaseState { get; }

    string LeaseExpiresAt { get; }

    string LeaseHolder { get; }

    string LeaseTakeoverCount { get; }
}

internal sealed class TimeJobsTable : JobsTable, IJobsLeasedTable
{
    public TimeJobsTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "TimeJobs")
    {
        Id = Column(nameof(Id));
        Function = Column(nameof(Function));
        ContractVersion = Column(nameof(ContractVersion));
        CorrelationId = Column(nameof(CorrelationId));
        CausationId = Column(nameof(CausationId));
        Description = Column(nameof(Description));
        InitIdentifier = Column(nameof(InitIdentifier));
        TenantId = Column(nameof(TenantId));
        Culture = Column(nameof(Culture));
        UICulture = Column(nameof(UICulture));
        CreatedAt = Column(nameof(CreatedAt));
        UpdatedAt = Column(nameof(UpdatedAt));
        ChangedAt = Column(nameof(ChangedAt));
        BusinessKey = Column(nameof(BusinessKey));
        IntentFingerprint = Column(nameof(IntentFingerprint));
        FingerprintAlgorithm = Column(nameof(FingerprintAlgorithm));
        Generation = Column(nameof(Generation));
        IsCurrentGeneration = Column(nameof(IsCurrentGeneration));
        TraceParent = Column(nameof(TraceParent));
        Status = Column(nameof(Status));
        LeaseGeneration = Column(nameof(LeaseGeneration));
        LeaseState = Column(nameof(LeaseState));
        LeaseExpiresAt = Column(nameof(LeaseExpiresAt));
        LeaseHolder = Column(nameof(LeaseHolder));
        LeaseTakeoverCount = Column(nameof(LeaseTakeoverCount));
        Request = Column(nameof(Request));
        ScheduledAt = Column(nameof(ScheduledAt));
        AuthoredScheduledAt = Column(nameof(AuthoredScheduledAt));
        ExecutedAt = Column(nameof(ExecutedAt));
        CancelRequested = Column(nameof(CancelRequested));
        CancelRequestedAt = Column(nameof(CancelRequestedAt));
        EligibleAt = Column(nameof(EligibleAt));
        IncompatibleBackoffUntil = Column(nameof(IncompatibleBackoffUntil));
        AttemptStartedAt = Column(nameof(AttemptStartedAt));
        OnNodeDeath = Column(nameof(OnNodeDeath));
        ExceptionMessage = Column(nameof(ExceptionMessage));
        FailureFingerprint = Column(nameof(FailureFingerprint));
        SkippedReason = Column(nameof(SkippedReason));
        ElapsedMilliseconds = Column(nameof(ElapsedMilliseconds));
        ProgressPercent = Column(nameof(ProgressPercent));
        ProgressMessage = Column(nameof(ProgressMessage));
        ProgressUpdatedAt = Column(nameof(ProgressUpdatedAt));
        Retries = Column(nameof(Retries));
        RetryCount = Column(nameof(RetryCount));
        RetryDelays = Column(nameof(RetryDelays));
        ParentId = Column(nameof(ParentId));
        RunCondition = Column(nameof(RunCondition));
        WorkflowId = Column(nameof(WorkflowId));
        JoinId = Column(nameof(JoinId));
        JoinPolicy = Column(nameof(JoinPolicy));
        StepName = Column(nameof(StepName));
        ResultName = Column(nameof(ResultName));
        ResultVersion = Column(nameof(ResultVersion));
        DecisionPath = Column(nameof(DecisionPath));
        DeclaredDecisionPaths = Column(nameof(DeclaredDecisionPaths));
        SelectedDecisionPath = Column(nameof(SelectedDecisionPath));
        SignalName = Column(nameof(SignalName));
        SignalVersion = Column(nameof(SignalVersion));
        SignalOccurrence = Column(nameof(SignalOccurrence));
        WaitTimeoutTicks = Column(nameof(WaitTimeoutTicks));
        MaxLatenessTicks = Column(nameof(MaxLatenessTicks));
        WaitArmedAt = Column(nameof(WaitArmedAt));
        HasDirectWaitChild = Column(nameof(HasDirectWaitChild));
        HasStaticCompensation = Column(nameof(HasStaticCompensation));
        CompensationForStepId = Column(nameof(CompensationForStepId));
        CompensationOrdinal = Column(nameof(CompensationOrdinal));
        CompensationRound = Column(nameof(CompensationRound));
        CompensationAttemptTimeoutTicks = Column(nameof(CompensationAttemptTimeoutTicks));
        RequestedScheduledAt = Column(nameof(RequestedScheduledAt));
        SchedulePolicyName = Column(nameof(SchedulePolicyName));

        ParentForeignKey = Constraint("FK", "TimeJobs", "ParentId");
        ParentIdIndex = Index("ParentId");
        ScheduledAtIndex = Index("ScheduledAt", "Id");
        FunctionIndex = Index("Function", "Id");
        CorrelationIdIndex = Index("CorrelationId");
        ChangedAtIndex = Index("ChangedAt", "Id");
        ClaimableIndex = Index("ScheduledAt", "Id", "Claimable");
        JoinIdIndex = Index("JoinId");
        WorkflowIdIndex = Index("WorkflowId");
        WorkflowResultNameIndex = Index("WorkflowId", "ResultName");
        IdleChildrenIndex = Index("ParentId", "Idle");
        CompensationStepIndex = Constraint("UX", "CompensationForStepId", "CompensationOrdinal");
        DispatchGraceIndex = Index("DispatchGrace");
        RetentionIndex = Index("Retention");
        StatusScheduledAtIndex = Index("Status", "ScheduledAt");
        FailureGroupIndex = Index("Function", "FailureFingerprint", "Status");
        TenantKeyGenerationIndex = Constraint("UX", "KeyGeneration", "Tenant");
        SystemKeyGenerationIndex = Constraint("UX", "KeyGeneration", "System");
        TenantCurrentKeyIndex = Constraint("UX", "CurrentKey", "Tenant");
        SystemCurrentKeyIndex = Constraint("UX", "CurrentKey", "System");
        ActiveLeaseIndex = Index("ActiveLease");
        TenantIdIndex = Index("TenantId", "ScheduledAt", "Id");
        PayloadIndex = Index("Request");
        KeyedMetadataCheck = Constraint("CK", "KeyedMetadata");
    }

    public string Id { get; }
    public string Function { get; }
    public string ContractVersion { get; }
    public string CorrelationId { get; }
    public string CausationId { get; }
    public string Description { get; }
    public string InitIdentifier { get; }
    public string TenantId { get; }
    public string Culture { get; }
    public string UICulture { get; }
    public string CreatedAt { get; }
    public string UpdatedAt { get; }
    public string ChangedAt { get; }
    public string BusinessKey { get; }
    public string IntentFingerprint { get; }
    public string FingerprintAlgorithm { get; }
    public string Generation { get; }
    public string IsCurrentGeneration { get; }
    public string TraceParent { get; }
    public string Status { get; }
    public string LeaseGeneration { get; }
    public string LeaseState { get; }
    public string LeaseExpiresAt { get; }
    public string LeaseHolder { get; }
    public string LeaseTakeoverCount { get; }
    public string Request { get; }
    public string ScheduledAt { get; }
    public string AuthoredScheduledAt { get; }
    public string ExecutedAt { get; }
    public string CancelRequested { get; }
    public string CancelRequestedAt { get; }
    public string EligibleAt { get; }
    public string IncompatibleBackoffUntil { get; }
    public string AttemptStartedAt { get; }
    public string OnNodeDeath { get; }
    public string ExceptionMessage { get; }
    public string FailureFingerprint { get; }
    public string SkippedReason { get; }
    public string ElapsedMilliseconds { get; }
    public string ProgressPercent { get; }
    public string ProgressMessage { get; }
    public string ProgressUpdatedAt { get; }
    public string Retries { get; }
    public string RetryCount { get; }
    public string RetryDelays { get; }
    public string ParentId { get; }
    public string RunCondition { get; }
    public string WorkflowId { get; }
    public string JoinId { get; }
    public string JoinPolicy { get; }
    public string StepName { get; }
    public string ResultName { get; }
    public string ResultVersion { get; }
    public string DecisionPath { get; }
    public string DeclaredDecisionPaths { get; }
    public string SelectedDecisionPath { get; }
    public string SignalName { get; }
    public string SignalVersion { get; }
    public string SignalOccurrence { get; }
    public string WaitTimeoutTicks { get; }
    public string MaxLatenessTicks { get; }
    public string WaitArmedAt { get; }
    public string HasDirectWaitChild { get; }
    public string HasStaticCompensation { get; }
    public string CompensationForStepId { get; }
    public string CompensationOrdinal { get; }
    public string CompensationRound { get; }
    public string CompensationAttemptTimeoutTicks { get; }

    public string RequestedScheduledAt { get; }

    public string SchedulePolicyName { get; }

    public string ParentForeignKey { get; }
    public string ParentIdIndex { get; }
    public string ScheduledAtIndex { get; }
    public string FunctionIndex { get; }
    public string CorrelationIdIndex { get; }
    public string ChangedAtIndex { get; }
    public string ClaimableIndex { get; }
    public string JoinIdIndex { get; }
    public string WorkflowIdIndex { get; }
    public string WorkflowResultNameIndex { get; }
    public string IdleChildrenIndex { get; }
    public string CompensationStepIndex { get; }
    public string DispatchGraceIndex { get; }
    public string RetentionIndex { get; }
    public string StatusScheduledAtIndex { get; }
    public string FailureGroupIndex { get; }
    public string TenantKeyGenerationIndex { get; }
    public string SystemKeyGenerationIndex { get; }
    public string TenantCurrentKeyIndex { get; }
    public string SystemCurrentKeyIndex { get; }
    public string ActiveLeaseIndex { get; }
    public string KeyedMetadataCheck { get; }
    public string TenantIdIndex { get; }
    public string PayloadIndex { get; }
}

internal sealed class CronJobsTable : JobsTable
{
    public CronJobsTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "CronJobs")
    {
        Id = Column(nameof(Id));
        Function = Column(nameof(Function));
        ContractVersion = Column(nameof(ContractVersion));
        CorrelationId = Column(nameof(CorrelationId));
        CausationId = Column(nameof(CausationId));
        Description = Column(nameof(Description));
        InitIdentifier = Column(nameof(InitIdentifier));
        TenantId = Column(nameof(TenantId));
        Culture = Column(nameof(Culture));
        UICulture = Column(nameof(UICulture));
        CreatedAt = Column(nameof(CreatedAt));
        UpdatedAt = Column(nameof(UpdatedAt));
        ChangedAt = Column(nameof(ChangedAt));
        Expression = Column(nameof(Expression));
        TimeZoneId = Column(nameof(TimeZoneId));
        IsPaused = Column(nameof(IsPaused));
        ScheduleRevision = Column(nameof(ScheduleRevision));
        ReconciledThrough = Column(nameof(ReconciledThrough));
        NextDueAt = Column(nameof(NextDueAt));
        EvaluationFingerprint = Column(nameof(EvaluationFingerprint));
        FingerprintFailureCount = Column(nameof(FingerprintFailureCount));
        FingerprintRetryAfter = Column(nameof(FingerprintRetryAfter));
        MissedRunGraceSeconds = Column(nameof(MissedRunGraceSeconds));
        OnMissedRun = Column(nameof(OnMissedRun));
        OnOverlap = Column(nameof(OnOverlap));
        Request = Column(nameof(Request));
        Retries = Column(nameof(Retries));
        RetryDelays = Column(nameof(RetryDelays));
        OnNodeDeath = Column(nameof(OnNodeDeath));
        WorkflowTemplate = Column(nameof(WorkflowTemplate));
        WorkflowTemplateHash = Column(nameof(WorkflowTemplateHash));
        SchedulePolicyName = Column(nameof(SchedulePolicyName));
        SchedulePolicyVersion = Column(nameof(SchedulePolicyVersion));

        NextDueIndex = Index("IsPaused", "NextDueAt");
        EvaluationFingerprintIndex = Index("EvaluationFingerprint");
        FingerprintRetryIndex = Index("FingerprintRetryAfter", "Id");
        ExpressionIndex = Index("Expression");
        FunctionExpressionIndex = Index("Function", "Expression");
        ChangedAtIndex = Index("ChangedAt", "Id");
    }

    public string Id { get; }
    public string Function { get; }
    public string ContractVersion { get; }
    public string CorrelationId { get; }
    public string CausationId { get; }
    public string Description { get; }
    public string InitIdentifier { get; }
    public string TenantId { get; }
    public string Culture { get; }
    public string UICulture { get; }
    public string CreatedAt { get; }
    public string UpdatedAt { get; }
    public string ChangedAt { get; }
    public string Expression { get; }
    public string TimeZoneId { get; }
    public string IsPaused { get; }
    public string ScheduleRevision { get; }
    public string ReconciledThrough { get; }
    public string NextDueAt { get; }
    public string EvaluationFingerprint { get; }
    public string FingerprintFailureCount { get; }
    public string FingerprintRetryAfter { get; }
    public string MissedRunGraceSeconds { get; }
    public string OnMissedRun { get; }
    public string OnOverlap { get; }
    public string Request { get; }
    public string Retries { get; }
    public string RetryDelays { get; }
    public string OnNodeDeath { get; }
    public string WorkflowTemplate { get; }
    public string WorkflowTemplateHash { get; }
    public string SchedulePolicyName { get; }
    public string SchedulePolicyVersion { get; }

    public string NextDueIndex { get; }
    public string EvaluationFingerprintIndex { get; }
    public string FingerprintRetryIndex { get; }
    public string ExpressionIndex { get; }
    public string FunctionExpressionIndex { get; }
    public string ChangedAtIndex { get; }
}

internal sealed class CronJobOccurrencesTable : JobsTable, IJobsLeasedTable
{
    public CronJobOccurrencesTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "CronJobOccurrences")
    {
        Id = Column(nameof(Id));
        Function = Column(nameof(Function));
        ContractVersion = Column(nameof(ContractVersion));
        Request = Column(nameof(Request));
        CorrelationId = Column(nameof(CorrelationId));
        CausationId = Column(nameof(CausationId));
        TenantId = Column(nameof(TenantId));
        Culture = Column(nameof(Culture));
        UICulture = Column(nameof(UICulture));
        TraceParent = Column(nameof(TraceParent));
        Status = Column(nameof(Status));
        LeaseGeneration = Column(nameof(LeaseGeneration));
        LeaseState = Column(nameof(LeaseState));
        LeaseExpiresAt = Column(nameof(LeaseExpiresAt));
        LeaseHolder = Column(nameof(LeaseHolder));
        LeaseTakeoverCount = Column(nameof(LeaseTakeoverCount));
        ScheduledAt = Column(nameof(ScheduledAt));
        CronJobId = Column(nameof(CronJobId));
        ExecutedAt = Column(nameof(ExecutedAt));
        OnNodeDeath = Column(nameof(OnNodeDeath));
        ExceptionMessage = Column(nameof(ExceptionMessage));
        FailureFingerprint = Column(nameof(FailureFingerprint));
        SkippedReason = Column(nameof(SkippedReason));
        Disposition = Column(nameof(Disposition));
        ElapsedMilliseconds = Column(nameof(ElapsedMilliseconds));
        ProgressPercent = Column(nameof(ProgressPercent));
        ProgressMessage = Column(nameof(ProgressMessage));
        ProgressUpdatedAt = Column(nameof(ProgressUpdatedAt));
        RetryCount = Column(nameof(RetryCount));
        RecoveredFrom = Column(nameof(RecoveredFrom));
        CreatedAt = Column(nameof(CreatedAt));
        UpdatedAt = Column(nameof(UpdatedAt));
        ChangedAt = Column(nameof(ChangedAt));
        WorkflowInstanceId = Column(nameof(WorkflowInstanceId));
        IsWorkflowOccurrence = Column(nameof(IsWorkflowOccurrence));

        CronJobForeignKey = Constraint("FK", "CronJobs", "CronJobId");
        CronJobScheduledAtIndex = Index("CronJobId", "ScheduledAt", "Id");
        ScheduledAtIndex = Index("ScheduledAt", "Id");
        ClaimableIndex = Index("ScheduledAt", "Id", "Claimable");
        LiveInstantIndex = Constraint("UQ", "CronJobId", "ScheduledAt");
        RetentionIndex = Index("Retention");
        StatusScheduledAtIndex = Index("Status", "ScheduledAt");
        FailureGroupIndex = Index("Function", "FailureFingerprint", "Status");
        FunctionIndex = Index("Function", "Id");
        CorrelationIdIndex = Index("CorrelationId");
        ChangedAtIndex = Index("ChangedAt", "Id");
        ActiveLeaseIndex = Index("ActiveLease");
        TenantIdIndex = Index("TenantId", "ScheduledAt", "Id");
    }

    public string Id { get; }
    public string Function { get; }
    public string ContractVersion { get; }
    public string Request { get; }
    public string CorrelationId { get; }
    public string CausationId { get; }
    public string TenantId { get; }
    public string Culture { get; }
    public string UICulture { get; }
    public string TraceParent { get; }
    public string Status { get; }
    public string LeaseGeneration { get; }
    public string LeaseState { get; }
    public string LeaseExpiresAt { get; }
    public string LeaseHolder { get; }
    public string LeaseTakeoverCount { get; }
    public string ScheduledAt { get; }
    public string CronJobId { get; }
    public string ExecutedAt { get; }
    public string OnNodeDeath { get; }
    public string ExceptionMessage { get; }
    public string FailureFingerprint { get; }
    public string SkippedReason { get; }
    public string Disposition { get; }
    public string ElapsedMilliseconds { get; }
    public string ProgressPercent { get; }
    public string ProgressMessage { get; }
    public string ProgressUpdatedAt { get; }
    public string RetryCount { get; }
    public string RecoveredFrom { get; }
    public string CreatedAt { get; }
    public string UpdatedAt { get; }
    public string ChangedAt { get; }
    public string WorkflowInstanceId { get; }
    public string IsWorkflowOccurrence { get; }

    public string CronJobForeignKey { get; }
    public string CronJobScheduledAtIndex { get; }
    public string ScheduledAtIndex { get; }
    public string ClaimableIndex { get; }
    public string LiveInstantIndex { get; }
    public string RetentionIndex { get; }
    public string StatusScheduledAtIndex { get; }
    public string FailureGroupIndex { get; }
    public string FunctionIndex { get; }
    public string CorrelationIdIndex { get; }
    public string ChangedAtIndex { get; }
    public string ActiveLeaseIndex { get; }
    public string TenantIdIndex { get; }
}

internal sealed class IdempotencyReservationsTable : JobsTable
{
    public IdempotencyReservationsTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "TimeJobIdempotencyReservations")
    {
        ScopeKey = Column(nameof(ScopeKey));
        Function = Column(nameof(Function));
        ContractVersion = Column(nameof(ContractVersion));
        IdempotencyKey = Column(nameof(IdempotencyKey));
        TenantId = Column(nameof(TenantId));
        JobId = Column(nameof(JobId));
        ExpiresAt = Column(nameof(ExpiresAt));
        CreatedAt = Column(nameof(CreatedAt));
        UpdatedAt = Column(nameof(UpdatedAt));
        ExpiresAtIndex = Index("ExpiresAt");
    }

    public string ScopeKey { get; }
    public string Function { get; }
    public string ContractVersion { get; }
    public string IdempotencyKey { get; }
    public string TenantId { get; }
    public string JobId { get; }
    public string ExpiresAt { get; }
    public string CreatedAt { get; }
    public string UpdatedAt { get; }
    public string ExpiresAtIndex { get; }
}

/// <summary>The attempt history of one kind of run; time jobs and cron occurrences share the shape.</summary>
internal sealed class JobAttemptsTable : JobsTable
{
    public JobAttemptsTable(ISqlDialect dialect, string schema, string pascalName, string pascalRunTable)
        : base(dialect, schema, pascalName)
    {
        RunId = Column(nameof(RunId));
        Number = Column(nameof(Number));
        OwnerId = Column(nameof(OwnerId));
        StartedAt = Column(nameof(StartedAt));
        EndedAt = Column(nameof(EndedAt));
        Outcome = Column(nameof(Outcome));
        ExceptionMessage = Column(nameof(ExceptionMessage));
        FailureFingerprint = Column(nameof(FailureFingerprint));
        RunForeignKey = Constraint("FK", pascalRunTable, "RunId");
        StartedAtIndex = Index("StartedAt");
    }

    public string RunId { get; }
    public string Number { get; }
    public string OwnerId { get; }
    public string StartedAt { get; }
    public string EndedAt { get; }
    public string Outcome { get; }
    public string ExceptionMessage { get; }
    public string FailureFingerprint { get; }
    public string RunForeignKey { get; }
    public string StartedAtIndex { get; }
}

internal sealed class WorkflowInstancesTable : JobsTable
{
    public WorkflowInstancesTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "WorkflowInstances")
    {
        Id = Column(nameof(Id));
        Name = Column(nameof(Name));
        RootFunction = Column(nameof(RootFunction));
        Status = Column(nameof(Status));
        Revision = Column(nameof(Revision));
        EndReason = Column(nameof(EndReason));
        DeadlineAt = Column(nameof(DeadlineAt));
        CurrentCompensationRound = Column(nameof(CurrentCompensationRound));
        TenantId = Column(nameof(TenantId));
        CorrelationId = Column(nameof(CorrelationId));
        RetentionSeconds = Column(nameof(RetentionSeconds));
        PurgeAfter = Column(nameof(PurgeAfter));
        CreatedAt = Column(nameof(CreatedAt));
        CompletedAt = Column(nameof(CompletedAt));
        ChangedAt = Column(nameof(ChangedAt));
        CronJobId = Column(nameof(CronJobId));

        StatusIndex = Index("Status", "CreatedAt");
        CronJobIdIndex = Index("CronJobId", "Status");
        DeadlineIndex = Index("DeadlineAt", "Id");
        PurgeAfterIndex = Index("PurgeAfter");
        ChangedAtIndex = Index("ChangedAt", "Id");
    }

    public string Id { get; }
    public string Name { get; }
    public string RootFunction { get; }
    public string Status { get; }
    public string Revision { get; }
    public string EndReason { get; }
    public string DeadlineAt { get; }
    public string CurrentCompensationRound { get; }
    public string TenantId { get; }
    public string CorrelationId { get; }
    public string RetentionSeconds { get; }
    public string PurgeAfter { get; }
    public string CreatedAt { get; }
    public string CompletedAt { get; }
    public string ChangedAt { get; }
    public string CronJobId { get; }

    public string StatusIndex { get; }
    public string CronJobIdIndex { get; }
    public string DeadlineIndex { get; }
    public string PurgeAfterIndex { get; }
    public string ChangedAtIndex { get; }
}

internal sealed class JobValuesTable : JobsTable
{
    public JobValuesTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "JobValues")
    {
        OwnerKind = Column(nameof(OwnerKind));
        OwnerId = Column(nameof(OwnerId));
        ValueKind = Column(nameof(ValueKind));
        Name = Column(nameof(Name));
        Version = Column(nameof(Version));
        Payload = Column(nameof(Payload));
        SavedAt = Column(nameof(SavedAt));
    }

    public string OwnerKind { get; }
    public string OwnerId { get; }
    public string ValueKind { get; }
    public string Name { get; }
    public string Version { get; }
    public string Payload { get; }
    public string SavedAt { get; }
}

internal sealed class JobSignalKeysTable : JobsTable
{
    public JobSignalKeysTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "JobSignalKeys")
    {
        Id = Column(nameof(Id));
        ScopeKey = Column(nameof(ScopeKey));
        SignalName = Column(nameof(SignalName));
        Occurrence = Column(nameof(Occurrence));
        TenantId = Column(nameof(TenantId));
        OwnerJobId = Column(nameof(OwnerJobId));
        WorkflowId = Column(nameof(WorkflowId));
        ExpectedVersion = Column(nameof(ExpectedVersion));
        State = Column(nameof(State));
        PayloadVersion = Column(nameof(PayloadVersion));
        PayloadDigest = Column(nameof(PayloadDigest));
        PendingPayload = Column(nameof(PendingPayload));
        ReceivedAt = Column(nameof(ReceivedAt));
        EarlyReplyExpiresAt = Column(nameof(EarlyReplyExpiresAt));
        ClosedAt = Column(nameof(ClosedAt));
        WorkflowDeletedAt = Column(nameof(WorkflowDeletedAt));
        TombstoneExpiresAt = Column(nameof(TombstoneExpiresAt));

        KeyIndex = Index("Key");
        OwnerJobIdIndex = Index("OwnerJobId");
        PendingPayloadIndex = Index("PendingPayload");
        WorkflowIdIndex = Index("WorkflowId");
        UnmatchedIndex = Index("Unmatched");
        UnmatchedReceivedAtIndex = Index("Unmatched_ReceivedAt");
        EarlyReplyExpiresAtIndex = Index("EarlyReplyExpiresAt");
        TombstoneExpiresAtIndex = Index("TombstoneExpiresAt");
    }

    public string Id { get; }
    public string ScopeKey { get; }
    public string SignalName { get; }
    public string Occurrence { get; }
    public string TenantId { get; }
    public string OwnerJobId { get; }
    public string WorkflowId { get; }
    public string ExpectedVersion { get; }
    public string State { get; }
    public string PayloadVersion { get; }
    public string PayloadDigest { get; }
    public string PendingPayload { get; }
    public string ReceivedAt { get; }
    public string EarlyReplyExpiresAt { get; }
    public string ClosedAt { get; }
    public string WorkflowDeletedAt { get; }
    public string TombstoneExpiresAt { get; }

    public string KeyIndex { get; }
    public string OwnerJobIdIndex { get; }
    public string WorkflowIdIndex { get; }
    public string UnmatchedIndex { get; }
    public string UnmatchedReceivedAtIndex { get; }
    public string EarlyReplyExpiresAtIndex { get; }
    public string TombstoneExpiresAtIndex { get; }
    public string PendingPayloadIndex { get; }
}

internal sealed class JobSignalQuotaBucketsTable : JobsTable
{
    public JobSignalQuotaBucketsTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "JobSignalQuotaBuckets")
    {
        ScopeKey = Column(nameof(ScopeKey));
        SignalName = Column(nameof(SignalName));
        Revision = Column(nameof(Revision));
    }

    public string ScopeKey { get; }
    public string SignalName { get; }
    public string Revision { get; }
}

internal sealed class JobCompensationDescriptorsTable : JobsTable
{
    public JobCompensationDescriptorsTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "JobCompensationDescriptors")
    {
        Id = Column(nameof(Id));
        WorkflowId = Column(nameof(WorkflowId));
        StepId = Column(nameof(StepId));
        Ordinal = Column(nameof(Ordinal));
        IsStatic = Column(nameof(IsStatic));
        IsArmed = Column(nameof(IsArmed));
        ArmedAt = Column(nameof(ArmedAt));
        Function = Column(nameof(Function));
        ContractVersion = Column(nameof(ContractVersion));
        // The property name would push the derived unique-index names past PostgreSQL's 63 bytes.
        HasExplicitOperationKey = Column("HasExplicitKey");
        OperationKey = Column(nameof(OperationKey));
        Request = Column(nameof(Request));
        RequestDigest = Column(nameof(RequestDigest));
        RequestPayloadBytes = Column(nameof(RequestPayloadBytes));
        Description = Column(nameof(Description));
        Retries = Column(nameof(Retries));
        RetryDelays = Column(nameof(RetryDelays));
        Culture = Column(nameof(Culture));
        UICulture = Column(nameof(UICulture));
        AttemptTimeoutTicks = Column(nameof(AttemptTimeoutTicks));
        State = Column(nameof(State));
        UndoJobId = Column(nameof(UndoJobId));
        WaivedBy = Column(nameof(WaivedBy));
        WaivedReason = Column(nameof(WaivedReason));
        WaivedAt = Column(nameof(WaivedAt));
        CreatedAt = Column(nameof(CreatedAt));

        StepOrdinalIndex = Constraint("UX", "StepId", "Ordinal");
        IdentityIndex = Constraint("UX", "Identity");
        WorkflowStepIndex = Index("WorkflowId", "StepId", "Ordinal");
        UndoJobIdIndex = Index("UndoJobId");
        PayloadIndex = Index("Request");
    }

    public string Id { get; }
    public string WorkflowId { get; }
    public string StepId { get; }
    public string Ordinal { get; }
    public string IsStatic { get; }
    public string IsArmed { get; }
    public string ArmedAt { get; }
    public string Function { get; }
    public string ContractVersion { get; }
    public string HasExplicitOperationKey { get; }
    public string OperationKey { get; }
    public string Request { get; }
    public string RequestDigest { get; }
    public string RequestPayloadBytes { get; }
    public string Description { get; }
    public string Retries { get; }
    public string RetryDelays { get; }
    public string Culture { get; }
    public string UICulture { get; }
    public string AttemptTimeoutTicks { get; }
    public string State { get; }
    public string UndoJobId { get; }
    public string WaivedBy { get; }
    public string WaivedReason { get; }
    public string WaivedAt { get; }
    public string CreatedAt { get; }

    public string StepOrdinalIndex { get; }
    public string IdentityIndex { get; }
    public string WorkflowStepIndex { get; }
    public string UndoJobIdIndex { get; }
    public string PayloadIndex { get; }
}

internal sealed class JobWorkflowEventsTable : JobsTable
{
    public JobWorkflowEventsTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "JobWorkflowEvents")
    {
        WorkflowId = Column(nameof(WorkflowId));
        Revision = Column(nameof(Revision));
        Kind = Column(nameof(Kind));
        Status = Column(nameof(Status));
        EndReason = Column(nameof(EndReason));
        CompensationRound = Column(nameof(CompensationRound));
        TargetJobId = Column(nameof(TargetJobId));
        Actor = Column(nameof(Actor));
        Reason = Column(nameof(Reason));
        Diagnostics = Column(nameof(Diagnostics));
        OccurredAt = Column(nameof(OccurredAt));
    }

    public string WorkflowId { get; }
    public string Revision { get; }
    public string Kind { get; }
    public string Status { get; }
    public string EndReason { get; }
    public string CompensationRound { get; }
    public string TargetJobId { get; }
    public string Actor { get; }
    public string Reason { get; }
    public string Diagnostics { get; }
    public string OccurredAt { get; }
}

internal sealed class SchedulePoliciesTable : JobsTable
{
    public SchedulePoliciesTable(ISqlDialect dialect, string schema)
        : base(dialect, schema, "SchedulePolicies")
    {
        Name = Column(nameof(Name));
        Version = Column(nameof(Version));
        SeedOwner = Column(nameof(SeedOwner));
        Definition = Column(nameof(Definition));
        CreatedAt = Column(nameof(CreatedAt));
        UpdatedAt = Column(nameof(UpdatedAt));
    }

    public string Name { get; }
    public string Version { get; }
    public string SeedOwner { get; }
    public string Definition { get; }
    public string CreatedAt { get; }
    public string UpdatedAt { get; }
}
