// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.UnitOfWork;

/// <summary>
/// Turns off the rehearsal that runs a repeatable block twice in the <c>Development</c> and <c>Test</c> environments.
/// Configure it with <c>services.Configure&lt;UnitOfWorkRehearsalOptions&gt;(options =&gt; options.Enabled = false)</c>.
/// </summary>
/// <remarks>
/// <para>
/// A database fault makes production run a <c>RunAsync</c> block or a message consumer again, and code that cannot
/// survive a second run usually shows it only then. The rehearsal finds it on a developer's machine: the first pass runs
/// and rolls back, and the second pass commits. It covers a <c>RunAsync</c> block that owns its unit and its connection
/// or <c>DbContext</c>, and a consumer on the transactional inbox.
/// </para>
/// <para>
/// The rehearsal needs a registered <c>IHostEnvironment</c> whose environment is <c>Development</c> or <c>Test</c>.
/// Every other environment runs a block once, whatever this option says. One block opts out with
/// <see cref="IUnitOfWork.PreventRetry(string)" />, which also stops production from replaying it; one consumer opts out
/// with <c>Tune(identity, consumer =&gt; consumer.Rehearse(false))</c>.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class UnitOfWorkRehearsalOptions
{
    /// <summary>
    /// The runtime switch that sets the default of <see cref="Enabled" /> for the whole process:
    /// <c>Headless.UnitOfWork.Rehearsal</c>. A test project that counts calls in many hosts sets it once, with
    /// <c>&lt;RuntimeHostConfigurationOption Include="Headless.UnitOfWork.Rehearsal" Value="false" /&gt;</c>.
    /// </summary>
    public const string SwitchName = "Headless.UnitOfWork.Rehearsal";

    /// <summary>
    /// Gets or sets whether repeatable blocks and consumers are rehearsed in <c>Development</c> and <c>Test</c>. The
    /// default is <see langword="true" />, unless the <see cref="SwitchName" /> runtime switch turns it off.
    /// </summary>
    public bool Enabled { get; set; } = !AppContext.TryGetSwitch(SwitchName, out var enabled) || enabled;
}
