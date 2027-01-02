// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Headless.Dashboard;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Notifications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// A real host serving the unified dashboard at <c>/headless</c> under host authentication with the Notifications
/// module. <c>Bearer ops</c> and <c>Bearer viewer</c> may both view; <see cref="OperatorsPolicy"/> admits only
/// <c>Bearer ops</c>.
/// </summary>
internal sealed class NotificationsHost : IAsyncDisposable
{
    public const string Api = "/headless/api/notifications";

    /// <summary>A host policy only <c>Bearer ops</c> passes.</summary>
    public const string OperatorsPolicy = "Operators";

    public static readonly DateTimeOffset Now = new(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

    private NotificationsHost(WebApplication app, FakeNotificationLedgerInspector? fakeInspector)
    {
        App = app;
        FakeInspector = fakeInspector;
        Client = app.GetTestClient();
        // The session cookie is Secure, so it is issued and sent only on an https request.
        Client.BaseAddress = new Uri("https://localhost");
    }

    public WebApplication App { get; }

    public HttpClient Client { get; }

    public FakeNotificationLedgerInspector? FakeInspector { get; }

    public static async Task<NotificationsHost> StartAsync(
        CancellationToken cancellationToken,
        bool addNotifications = true,
        bool useRealInMemory = false,
        INotificationLedgerInspector? inspector = null,
        Action<HeadlessDashboardSetupBuilder>? addModule = null
    )
    {
        var fakeInspector =
            addNotifications && !useRealInMemory && inspector is null ? new FakeNotificationLedgerInspector() : null;

        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder
            .Services.AddAuthentication(RoleBearerHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, RoleBearerHandler>(RoleBearerHandler.SchemeName, _ => { });
        builder
            .Services.AddAuthorizationBuilder()
            .AddPolicy("Viewers", policy => policy.RequireRole("ops", "viewer"))
            .AddPolicy(OperatorsPolicy, policy => policy.RequireRole("ops"));

        if (useRealInMemory)
        {
            AddNotificationsWithMessaging(builder.Services);
        }
        else if (inspector is not null)
        {
            builder.Services.AddSingleton(inspector);
        }
        else if (fakeInspector is not null)
        {
            builder.Services.AddSingleton<INotificationLedgerInspector>(fakeInspector);
        }

        builder.Services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithHostAuthentication(host => host.ViewPolicy = "Viewers");

            if (addModule is null)
            {
                dashboard.AddNotifications();
            }
            else
            {
                addModule(dashboard);
            }
        });

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        try
        {
            app.MapHeadlessDashboard();
            await app.StartAsync(cancellationToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return new NotificationsHost(app, fakeInspector);
    }

    /// <summary>Adds in-memory notifications with what a host needs to start them: messaging for delivery, jobs for the sweep.</summary>
    public static void AddNotificationsWithMessaging(IServiceCollection services)
    {
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.AddHeadlessJobs(static jobs => jobs.DisableBackgroundServices());
        services.AddHeadlessNotifications(static setup => setup.UseInMemory().UseMessagingDelivery());
    }

    public async Task<string> SignInAsync(string role, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/headless/api/auth/session", UriKind.Relative)
        );
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + role);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        using var response = await Client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var cookie = response
            .Headers.GetValues("Set-Cookie")
            .First(value => value.StartsWith("__Host-", StringComparison.Ordinal));

        return cookie[..cookie.IndexOf(';', StringComparison.Ordinal)];
    }

    public async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        string? cookie,
        CancellationToken cancellationToken,
        HttpContent? content = null
    )
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = content };

        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-Headless-Dashboard-Channel", "ui");

        return await Client.SendAsync(request, cancellationToken);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(
        string path,
        CancellationToken cancellationToken
    )
    {
        var cookie = await SignInAsync("viewer", cancellationToken);
        using var response = await SendAsync(HttpMethod.Get, Api + path, cookie, cancellationToken);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(text.Length == 0 ? "null" : text);

        return (response.StatusCode, document.RootElement.Clone());
    }

    public static NotificationSendRecord Record(
        Guid id,
        string tenantId = "acme",
        string eventId = "order-shipped:1001",
        string notificationType = "orders.shipped",
        string templateCode = "order_shipped",
        string channel = NotificationChannels.Email,
        string recipientKind = "user",
        string recipientId = "u-1",
        string? locale = "en-US",
        NotificationSendStatus sendStatus = NotificationSendStatus.Sent,
        NotificationDeliveryStatus deliveryStatus = NotificationDeliveryStatus.Delivered,
        string? denialReason = null,
        string? providerMessageId = "msg-1",
        string? callbackToken = "secret-callback-token-must-never-leak",
        string? failureKind = null,
        string? failureError = null,
        string? failureCode = null,
        string? deliveryFailureCode = null,
        NotificationReference? reference = null,
        int attemptCount = 1,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? dueAt = null,
        RowLeaseState leaseState = RowLeaseState.Settled
    )
    {
        var created = createdAt ?? Now.AddMinutes(-10);

        return new NotificationSendRecord
        {
            Id = id,
            TenantId = tenantId,
            EventId = eventId,
            NotificationType = notificationType,
            TemplateCode = templateCode,
            Channel = channel,
            RecipientKind = recipientKind,
            RecipientId = recipientId,
            Locale = locale,
            SenderName = "transactional",
            IsCritical = true,
            SendStatus = sendStatus,
            DeliveryStatus = deliveryStatus,
            DenialReason = denialReason,
            ProviderMessageId = providerMessageId,
            CallbackToken = callbackToken,
            FailureKind = failureKind,
            FailureError = failureError,
            FailureCode = failureCode,
            DeliveryFailureCode = deliveryFailureCode,
            Reference = reference,
            AttemptCount = attemptCount,
            CreatedAt = created,
            UpdatedAt = created.AddSeconds(5),
            DueAt = dueAt ?? created,
            SentAt = sendStatus == NotificationSendStatus.Sent ? created.AddSeconds(2) : null,
            DeliveredAt = deliveryStatus >= NotificationDeliveryStatus.Delivered ? created.AddSeconds(5) : null,
            LastCallbackAt = deliveryStatus > NotificationDeliveryStatus.None ? created.AddSeconds(5) : null,
            ExpiresAt = null,
            LeaseGeneration = attemptCount,
            LeaseState = leaseState,
            LeaseExpiresAt = leaseState == RowLeaseState.Active ? created.AddMinutes(2) : null,
            LeaseHolder = attemptCount > 0 ? "worker-1#abcd" : null,
            LeaseTakeoverCount = leaseState == RowLeaseState.Abandoned ? 1 : 0,
        };
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
    }

    internal sealed class RoleBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestBearer";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();

            if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var role = header["Bearer ".Length..];
            var identity = new ClaimsIdentity([new(ClaimTypes.Name, role), new(ClaimTypes.Role, role)], SchemeName);

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new(identity), SchemeName)));
        }
    }
}

/// <summary>Deterministic in-memory <see cref="INotificationLedgerInspector"/> with fault and cap controls.</summary>
internal sealed class FakeNotificationLedgerInspector : INotificationLedgerInspector
{
    public List<NotificationSendRecord> Records { get; } = [];

    public Exception? Fault { get; set; }

    public int CountCap { get; set; } = NotificationLedgerCount.DefaultCap;

    public int LastPageSize { get; private set; }

    public ValueTask<NotificationSendRecord?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Fault is not null)
        {
            throw Fault;
        }

        return ValueTask.FromResult(Records.FirstOrDefault(r => r.Id == id));
    }

    public ValueTask<NotificationSendRecord?> GetByKeyAsync(
        string? tenantId,
        string eventId,
        string channel,
        string recipientKind,
        string recipientId,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Fault is not null)
        {
            throw Fault;
        }

        var normalized = tenantId ?? string.Empty;

        return ValueTask.FromResult(
            Records.FirstOrDefault(r =>
                string.Equals(r.TenantId, normalized, StringComparison.Ordinal)
                && string.Equals(r.EventId, eventId, StringComparison.Ordinal)
                && string.Equals(r.Channel, channel, StringComparison.Ordinal)
                && string.Equals(r.RecipientKind, recipientKind, StringComparison.Ordinal)
                && string.Equals(r.RecipientId, recipientId, StringComparison.Ordinal)
            )
        );
    }

    public ValueTask<NotificationLedgerPage> ListAsync(
        NotificationLedgerQuery query,
        NotificationLedgerPosition? after = null,
        int pageSize = 50,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Fault is not null)
        {
            throw Fault;
        }

        LastPageSize = pageSize;

        var ordered = _Filter(query)
            .OrderByDescending(r => r.CreatedAt)
            .ThenByDescending(r => r.Id)
            .Where(r =>
                after is null
                || r.CreatedAt < after.CreatedAt
                || (r.CreatedAt == after.CreatedAt && r.Id.CompareTo(after.Id) < 0)
            )
            .ToList();

        var items = ordered.Take(pageSize).ToList();
        var next =
            ordered.Count > pageSize && items.Count > 0
                ? new NotificationLedgerPosition { CreatedAt = items[^1].CreatedAt, Id = items[^1].Id }
                : null;

        return ValueTask.FromResult(new NotificationLedgerPage { Items = items, Next = next });
    }

    public ValueTask<NotificationLedgerCounts> CountAsync(
        NotificationLedgerQuery query,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Fault is not null)
        {
            throw Fault;
        }

        var filtered = _Filter(query).ToList();

        NotificationLedgerCount CountStatus(NotificationSendStatus status)
        {
            var total = filtered.Count(r => r.SendStatus == status);
            var capped = total > CountCap;

            return new NotificationLedgerCount(capped ? CountCap : total, capped);
        }

        return ValueTask.FromResult(
            new NotificationLedgerCounts
            {
                Pending = CountStatus(NotificationSendStatus.Pending),
                Sent = CountStatus(NotificationSendStatus.Sent),
                Retrying = CountStatus(NotificationSendStatus.Retrying),
                Failed = CountStatus(NotificationSendStatus.Failed),
                Unknown = CountStatus(NotificationSendStatus.Unknown),
                Denied = CountStatus(NotificationSendStatus.Denied),
                Cancelled = CountStatus(NotificationSendStatus.Cancelled),
            }
        );
    }

    private IEnumerable<NotificationSendRecord> _Filter(NotificationLedgerQuery query) =>
        Records.Where(r =>
            (query.Tenant.IncludeAll || string.Equals(r.TenantId, query.Tenant.TenantId, StringComparison.Ordinal))
            && (query.EventId is null || string.Equals(r.EventId, query.EventId, StringComparison.Ordinal))
            && (
                query.NotificationType is null
                || string.Equals(r.NotificationType, query.NotificationType, StringComparison.Ordinal)
            )
            && (query.Channel is null || string.Equals(r.Channel, query.Channel, StringComparison.Ordinal))
            && (
                query.RecipientKind is null
                || string.Equals(r.RecipientKind, query.RecipientKind, StringComparison.Ordinal)
            )
            && (query.RecipientId is null || string.Equals(r.RecipientId, query.RecipientId, StringComparison.Ordinal))
            && (query.Reference is null || r.Reference == query.Reference)
            && (query.CreatedFrom is null || r.CreatedAt >= query.CreatedFrom)
            && (query.CreatedBefore is null || r.CreatedAt < query.CreatedBefore)
            && (query.Locale is null || string.Equals(r.Locale, query.Locale, StringComparison.Ordinal))
            && (query.SendStatus is null || r.SendStatus == query.SendStatus)
            && (query.DeliveryStatus is null || r.DeliveryStatus == query.DeliveryStatus)
        );
}
