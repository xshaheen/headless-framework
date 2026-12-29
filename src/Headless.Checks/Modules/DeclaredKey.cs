// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Headless.Hosting;

/// <summary>A permission, setting, or feature key that a project declares, as its generated module states it.</summary>
/// <param name="Name">The name the key is defined under.</param>
/// <param name="Member">The field that declares the key, with its type and namespace.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
[StructLayout(LayoutKind.Auto)]
public readonly record struct DeclaredKey(string Name, string Member);
