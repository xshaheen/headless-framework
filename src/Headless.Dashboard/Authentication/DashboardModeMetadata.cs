// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Dashboard;

/// <summary>
/// Marks an endpoint of a dashboard, open or protected, so that <see cref="DashboardModeChangePolicy"/> refuses its
/// requests after the dashboard's sign-in mode changed.
/// </summary>
/// <param name="AuthenticationName">The dashboard's authentication name.</param>
internal sealed record DashboardModeMetadata(string AuthenticationName);
