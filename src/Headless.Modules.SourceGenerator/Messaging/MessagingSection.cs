// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>
/// Registers every <c>[BusConsumer]</c> and <c>[QueueConsumer]</c> class of the project, with a typed dispatcher for each,
/// and every topic the project declares, and checks each request call against the responders the project can see.
/// </summary>
/// <remarks>
/// Declarations are found with <c>ForAttributeWithMetadataName</c> and reduced to value-equal models in their
/// transform, so every later step compares by value and is skipped when an edit does not change what it produces.
/// Diagnostics travel beside the models as <see cref="DiagnosticInfo"/>, so a consumer that only moves never re-emits its
/// source.
/// </remarks>
internal sealed class MessagingSection : ModuleSection
{
    private const string _Name = "Messaging";

    /// <summary>Tracking names of the pipeline steps; tests assert these stay cached on unrelated edits.</summary>
    internal static class TrackingNames
    {
        public const string BusConsumers = nameof(BusConsumers);
        public const string QueueConsumers = nameof(QueueConsumers);
        public const string GenerationResult = nameof(GenerationResult);
        public const string RegistrationModel = nameof(RegistrationModel);
        public const string Registrations = nameof(Registrations);
        public const string ConsumerDiagnostics = nameof(ConsumerDiagnostics);
        public const string RequestCalls = nameof(RequestCalls);
        public const string LocalResponders = nameof(LocalResponders);
        public const string ReferencedResponders = nameof(ReferencedResponders);
        public const string RequestDiagnostics = nameof(RequestDiagnostics);
        public const string TopicFields = nameof(TopicFields);
        public const string DeclaredTopics = nameof(DeclaredTopics);
    }

    public override string Name => _Name;

    public override IncrementalValueProvider<SectionOutput> Build(ModuleSectionContext context)
    {
        var busConsumers = context
            .Generator.SyntaxProvider.ForAttributeWithMetadataName(
                SourceGeneratorConstants.BusConsumerAttributeMetadataName,
                ConsumerParser.IsCandidate,
                ConsumerParser.ParseBus
            )
            .WhereNotNull()
            .WithTrackingName(TrackingNames.BusConsumers);

        var queueConsumers = context
            .Generator.SyntaxProvider.ForAttributeWithMetadataName(
                SourceGeneratorConstants.QueueConsumerAttributeMetadataName,
                ConsumerParser.IsCandidate,
                ConsumerParser.ParseQueue
            )
            .WhereNotNull()
            .WithTrackingName(TrackingNames.QueueConsumers);

        var generation = busConsumers
            .CollectEquatable()
            .Join(queueConsumers.CollectEquatable())
            .Join(context.AssemblyName)
            .Select(
                static (source, _) =>
                    MessagingRegistrationBuilder.Build(source.Left.Left, source.Left.Right, source.Right)
            )
            .WithTrackingName(TrackingNames.GenerationResult);

        var registrationModel = generation
            .Select(static (result, _) => result.Model)
            .WithTrackingName(TrackingNames.RegistrationModel);

        var declaredTopics = context
            .Generator.SyntaxProvider.CreateSyntaxProvider(TopicParser.IsCandidate, TopicParser.Parse)
            .WhereNotNull()
            .WithTrackingName(TrackingNames.TopicFields)
            .CollectEquatable()
            .Select(static (topics, _) => TopicParser.Combine(topics))
            .WithTrackingName(TrackingNames.DeclaredTopics);

        var registrations = registrationModel
            .Join(declaredTopics)
            .Join(context.AssemblyName)
            .Select(static (source, _) => _Register(source.Left.Left, source.Left.Right, source.Right))
            .WithTrackingName(TrackingNames.Registrations);

        var consumerDiagnostics = generation
            .Select(static (result, _) => result.Diagnostics)
            .WithTrackingName(TrackingNames.ConsumerDiagnostics);

        return registrations
            .Join(consumerDiagnostics)
            .Join(_CheckRequestCalls(context.Generator, registrationModel))
            .Select(
                static (source, _) =>
                    source.Left.Left with
                    {
                        Diagnostics = source
                            .Left.Left.Diagnostics.Concat(source.Left.Right)
                            .Concat(source.Right)
                            .ToEquatableArray(),
                    }
            );
    }

    private static SectionOutput _Register(
        MessagingRegistrationModel? consumerModel,
        DeclaredTopics declared,
        string assemblyName
    )
    {
        if (consumerModel is null && !declared.IsAny)
        {
            return SectionOutput.Empty;
        }

        var model = consumerModel
            ?? new MessagingRegistrationModel(assemblyName, EquatableArray<ConsumerRegistrationModel>.Empty);
        var topics = declared.Topics.Select(topic => topic.Expression).ToEquatableArray();
        var consumers = model.Consumers.SelectMany(registration => _Facts(registration.Consumer));

        return new(
            MessagingSourceEmitter.Emit(_Name, model with { Topics = topics }),
            declared.Topics.Select(_Fact).Concat(consumers).ToEquatableArray(),
            declared.Diagnostics
        )
        {
            // Consumers always have an effect. Topics alone have one only where messaging reads them.
            UsedBy = consumerModel is null
                ? new EquatableArray<string>([SourceGeneratorConstants.Package])
                : EquatableArray<string>.Empty,
        };
    }

    private static ModuleFact _Fact(TopicModel topic) =>
        new(
            topic.FactKind,
            topic.HolderTypeName,
            topic.Name,
            topic.MessageTypeName,
            topic.FieldName,
            topic.IsConsumedElsewhere
        );

    private static IEnumerable<ModuleFact> _Facts(ConsumerModel consumer)
    {
        var kind =
            consumer.Lane is ConsumerLane.Bus
                ? SourceGeneratorConstants.BusConsumerFactKind
                : SourceGeneratorConstants.QueueConsumerFactKind;
        var consumed = consumer
            .MessageTypeNames.Concat(consumer.BatchMessageTypeNames)
            .Select(message => new ModuleFact(kind, consumer.TypeName, consumer.Identity, message));
        var answered = consumer.Responders.Select(responder => new ModuleFact(
            SourceGeneratorConstants.ResponderFactKind,
            consumer.TypeName,
            consumer.Identity,
            $"{SourceGeneratorConstants.RespondInterfaceTypeName}<{responder.RequestTypeName}, {responder.ResponseTypeName}>"
        ));

        return consumed.Concat(answered);
    }

    /// <summary>
    /// Checks every <c>RequestAsync&lt;TRequest, TResponse&gt;</c> and <c>GetReplyAsync&lt;TRequest, TResponse&gt;</c>
    /// call against the responders the project can see: the ones this assembly registers and the ones its references
    /// state as module facts.
    /// </summary>
    /// <remarks>
    /// Referenced metadata is read from the compilation, which changes on every edit, so it is read only while the
    /// project makes such a call; the read is equal between edits, so the check after it stays cached.
    /// </remarks>
    private static IncrementalValueProvider<EquatableArray<DiagnosticInfo>> _CheckRequestCalls(
        IncrementalGeneratorInitializationContext context,
        IncrementalValueProvider<MessagingRegistrationModel?> registrationModel
    )
    {
        var requestCalls = context
            .SyntaxProvider.CreateSyntaxProvider(RequestCallParser.IsCandidate, RequestCallParser.Parse)
            .WhereNotNull()
            .WithTrackingName(TrackingNames.RequestCalls)
            .CollectEquatable();

        var localResponders = registrationModel
            .Select(
                static (model, _) =>
                    model is null
                        ? EquatableArray<ResponderModel>.Empty
                        : model
                            .Consumers.SelectMany(registration => registration.Consumer.Responders)
                            .ToEquatableArray()
            )
            .WithTrackingName(TrackingNames.LocalResponders);

        var referencedResponders = requestCalls
            .Join(context.CompilationProvider)
            .Select(
                static (source, cancellationToken) =>
                    source.Left.Count == 0
                        ? EquatableArray<ResponderModel>.Empty
                        : RequestCallParser.GetReferencedResponders(source.Right, cancellationToken)
            )
            .WithTrackingName(TrackingNames.ReferencedResponders);

        return requestCalls
            .Join(localResponders)
            .Join(referencedResponders)
            .Select(
                static (source, _) => RequestCallValidator.Validate(source.Left.Left, source.Left.Right, source.Right)
            )
            .WithTrackingName(TrackingNames.RequestDiagnostics);
    }
}
