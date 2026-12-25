// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Dashboard;

/// <summary>
/// Specifies authentication modes supported by dashboards.
/// </summary>
[PublicAPI]
public enum DashboardAuthenticationMode
{
    /// <summary>
    /// Serves the dashboard to everyone who can reach it, with no sign-in.
    /// </summary>
    Anonymous = 0,

    /// <summary>
    /// Uses basic authentication with a username and password.
    /// </summary>
    Basic = 1,

    /// <summary>
    /// Uses API key authentication passed as a bearer token.
    /// </summary>
    ApiKey = 2,

    /// <summary>
    /// Uses authentication from the host application.
    /// </summary>
    Host = 3,
}
