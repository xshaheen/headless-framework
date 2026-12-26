// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Settings;

/// <summary>
/// A setting key without its value type, for the calls that take several settings at once. Declare a
/// <see cref="Setting{T}"/>; use <see cref="FromRuntimeName{T}"/> for a name that exists only at run time.
/// </summary>
[PublicAPI]
public abstract class Setting
{
    private protected Setting(string name, SettingScope scope)
    {
        Name = Argument.IsNotNullOrWhiteSpace(name);
        Scope = Argument.IsInEnum(scope);
    }

    /// <summary>Gets the name the setting is defined and stored under.</summary>
    public string Name { get; }

    /// <summary>Gets the narrowest level that may hold a value.</summary>
    /// <remarks>
    /// The definition takes it from the key it is defined with, and the definition decides every read and write. The scope
    /// of a key made by <see cref="FromRuntimeName{T}"/> therefore matters only where that key defines the setting.
    /// </remarks>
    public SettingScope Scope { get; }

    /// <summary>
    /// Makes the key of a setting whose name is known only at run time, such as one an administrator picked from a list.
    /// </summary>
    /// <typeparam name="T">
    /// The type of the value. <see cref="string"/> reads and writes the stored text of any setting.
    /// </typeparam>
    /// <param name="name">The name of the setting.</param>
    /// <param name="scope">The narrowest level that may hold a value, for a key that defines a setting.</param>
    /// <returns>The key. It says nothing about whether the setting is defined.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    public static Setting<T> FromRuntimeName<T>(string name, SettingScope scope = SettingScope.User)
    {
        return new Setting<T>(name, scope);
    }

    /// <summary>Returns the name.</summary>
    public override string ToString() => Name;
}

/// <summary>
/// Names one setting, and fixes the type of its value and the narrowest level that may hold one. Declare it once in a
/// <c>static readonly</c> field: <c>public static readonly Setting&lt;int&gt; GracePeriodDays = new("Billing.GracePeriodDays",
/// SettingScope.Tenant);</c>
/// </summary>
/// <remarks>A string value is stored as it is and every other type as JSON.</remarks>
/// <typeparam name="T">The type of the value.</typeparam>
/// <param name="name">The name the setting is defined and stored under. A blank one is refused.</param>
/// <param name="scope">The narrowest level that may hold a value.</param>
[PublicAPI]
public sealed class Setting<T>(string name, SettingScope scope) : Setting(name, scope);
