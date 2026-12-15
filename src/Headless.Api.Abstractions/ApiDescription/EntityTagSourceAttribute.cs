// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Api;

/// <summary>Names the GET operation that returns the strong entity tag an If-Match write accepts.</summary>
/// <remarks>
/// <para>
/// OpenAPI uses the declaration in place of same-path inference. The referenced GET must appear in the generated
/// document for the source to appear. The read may supply the header through runtime behavior that its response
/// metadata does not describe. The declaration affects OpenAPI generation only.
/// </para>
/// <para>
/// Apply it to an MVC action or controller; an action's own declaration overrides its controller's. Use
/// <see cref="EntityTagSourceAttribute(Type, string)"/> or <see cref="EntityTagSourceAttribute{TController}"/> to
/// reference an MVC GET action by controller type and <c>nameof(...)</c> so renames stay compile-time checked.
/// </para>
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class EntityTagSourceAttribute : Attribute, IEntityTagSourceMetadata
{
    /// <summary>Declares the source GET by its published OpenAPI operation id.</summary>
    /// <param name="operationId">The source GET's published operation id.</param>
    /// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
    public EntityTagSourceAttribute(string operationId)
    {
        OperationId = Argument.IsNotNullOrWhiteSpace(operationId);
    }

    /// <summary>Declares the source GET by the concrete routed MVC controller type and action or method name.</summary>
    /// <param name="controllerType">
    /// The concrete routed MVC controller type that serves the source GET action (not an abstract base controller).
    /// </param>
    /// <param name="actionName">
    /// The method name (such as <c>nameof(OrdersController.GetByIdAsync)</c>) or MVC action name of the source GET.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="controllerType"/> or <paramref name="actionName"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="actionName"/> is empty or white space.</exception>
    public EntityTagSourceAttribute(Type controllerType, string actionName)
    {
        ControllerType = Argument.IsNotNull(controllerType);
        ActionName = Argument.IsNotNullOrWhiteSpace(actionName);
    }

    /// <inheritdoc />
    public string? OperationId { get; }

    /// <inheritdoc />
    public Type? ControllerType { get; }

    /// <inheritdoc />
    public string? ActionName { get; }
}

/// <summary>
/// Names the MVC GET action on <typeparamref name="TController"/> that returns the strong entity tag an If-Match write
/// accepts.
/// </summary>
/// <remarks>
/// OpenAPI resolves the reference to that GET action's published operation id after operation id assignment and
/// deduplication. Apply it to an MVC action or controller; an action's own declaration overrides its controller's. The
/// declaration affects OpenAPI generation only.
/// </remarks>
/// <typeparam name="TController">
/// The concrete routed MVC controller type that serves the source GET action (not an abstract base controller).
/// </typeparam>
/// <param name="actionName">
/// The method name (such as <c>nameof(OrdersController.GetByIdAsync)</c>) or MVC action name of the source GET.
/// </param>
/// <exception cref="ArgumentNullException"><paramref name="actionName"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="actionName"/> is empty or white space.</exception>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
public sealed class EntityTagSourceAttribute<TController>(string actionName) : Attribute, IEntityTagSourceMetadata
    where TController : class
{
    /// <inheritdoc />
    public Type ControllerType => typeof(TController);

    /// <inheritdoc />
    public string ActionName { get; } = Argument.IsNotNullOrWhiteSpace(actionName);

    string? IEntityTagSourceMetadata.OperationId => null;
}
