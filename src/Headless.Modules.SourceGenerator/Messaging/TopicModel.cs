// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>One topic field. Type names are fully qualified. Contains no location.</summary>
/// <param name="FactKind">Whether the message commits with a transaction, as the kind of the field's module fact.</param>
/// <param name="HolderTypeName">The class that declares the field.</param>
/// <param name="FieldName">The field's name, as metadata has it.</param>
/// <param name="MessageTypeName">The message type.</param>
/// <param name="Name">The literal message name.</param>
/// <param name="IsConsumedElsewhere">Whether another host or service consumes the message.</param>
internal sealed record TopicModel(
    string FactKind,
    string HolderTypeName,
    string FieldName,
    string MessageTypeName,
    string Name,
    bool IsConsumedElsewhere
)
{
    /// <summary>How generated code names the field.</summary>
    public string Expression => $"{HolderTypeName}.@{FieldName}";
}

/// <summary>What the parser found at one topic field.</summary>
/// <param name="Topic">The topic, or <see langword="null"/> when the field broke a rule.</param>
/// <param name="Location">The field, for the rule that compares fields.</param>
/// <param name="Diagnostics">Every rule the field broke.</param>
internal sealed record TopicResult(
    TopicModel? Topic,
    LocationInfo? Location,
    EquatableArray<DiagnosticInfo> Diagnostics
);

/// <summary>The topics one project declares.</summary>
/// <param name="IsAny">Whether the project declares a topic at all, a broken one included.</param>
/// <param name="Topics">The topics, one per message type, in the order of their fields' names.</param>
/// <param name="Diagnostics">Every rule the project's topics broke.</param>
internal sealed record DeclaredTopics(
    bool IsAny,
    EquatableArray<TopicModel> Topics,
    EquatableArray<DiagnosticInfo> Diagnostics
);
