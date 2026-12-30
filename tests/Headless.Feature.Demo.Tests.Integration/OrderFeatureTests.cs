// Copyright (c) Mahmoud Shaheen. All rights reserved.

#region test-class
using System.Net;
using System.Net.Http.Json;
using Headless.Caching;
using Headless.Jobs;
using Headless.Messaging.Testing;
using Headless.Permissions.Testing;
using Headless.Settings;
using Headless.Testing;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shop.Orders;

namespace Tests;

[Collection(nameof(DemoCollection))]
public sealed class OrderFeatureTests(DemoFixture fixture) : TestBase
{
    private readonly string _tenant = Guid.NewGuid().ToString("N");

    private HeadlessTestServer<Program> App => fixture.App;

    private MessagingTestHarness Messages => App.Services.GetRequiredService<MessagingTestHarness>();

#endregion

    #region feature-test
    [Fact]
    public async Task should_run_every_part_of_the_feature_when_an_order_is_placed()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);

        using var response = await clerk.PostAsJsonAsync("/orders", new PlaceOrder("A-1", "pen", 3), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(AbortToken));
        var placed = (await response.Content.ReadFromJsonAsync<OrderView>(AbortToken))!;
        response.Headers.Location!.ToString().Should().EndWith($"/orders/{placed.Id}");

        // The job confirms the order.
        await _WaitUntilConfirmedAsync(placed.Id);
        (await _GetAsync(clerk, placed.Id, AbortToken)).IsConfirmed.Should().BeTrue();

        // The consumer counts the message.
        await Messages.WaitForConsumedAsync<OrderPlaced>(x => x.OrderId == placed.Id, cancellationToken: AbortToken);
        (await _ReadAsync(db => db.ProductSales.ToListAsync(AbortToken)))
            .Should()
            .ContainSingle()
            .Which.Quantity.Should()
            .Be(3);

        // The domain event handler wrote its row once, although the unit's block can run twice.
        (await _ReadAsync(db => db.OrderHistory.ToListAsync(AbortToken)))
            .Should()
            .ContainSingle()
            .Which.OrderId.Should()
            .Be(placed.Id);
    }

    #endregion

    [Fact]
    public async Task should_send_no_message_and_run_no_job_when_the_order_rolls_back()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
        var first = await _PlaceAsync(clerk, new PlaceOrder("A-1", "pen", 1));

        // The handler publishes and enqueues before the save finds the duplicate.
        using var duplicate = await clerk.PostAsJsonAsync("/orders", new PlaceOrder("A-1", "pen", 10), AbortToken);
        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            duplicate,
            HttpStatusCode.Conflict,
            OrderErrors.Codes.DuplicateReference,
            cancellationToken: AbortToken
        );

        // A later order goes through the same outbox and job queue, so what the duplicate left would show by now.
        var last = await _PlaceAsync(clerk, new PlaceOrder("A-2", "pen", 100));
        await Messages.WaitForConsumedAsync<OrderPlaced>(x => x.OrderId == last.Id, cancellationToken: AbortToken);
        await _WaitUntilConfirmedAsync(last.Id);
        await Messages.WaitForConsumedAsync<OrderPlaced>(x => x.OrderId == first.Id, cancellationToken: AbortToken);

        Messages.Published.Select(x => x.Message).OfType<OrderPlaced>().Should().NotContain(x => x.Quantity == 10);
        (await _ReadAsync(db => db.ProductSales.SingleAsync(AbortToken))).Quantity.Should().Be(101);
        (await _CountJobsAsync(new JobRunQuery { Kind = JobRunKind.TimeJob }, AbortToken)).Should().Be(2);
        (await _ReadAsync(db => db.OrderHistory.CountAsync(AbortToken))).Should().Be(2);
    }

    #region tenant-test
    [Fact]
    public async Task should_answer_another_tenants_order_exactly_like_a_missing_one()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
        using var stranger = await fixture.CreateClerkAsync($"{_tenant}-other", AbortToken);
        var order = await _PlaceAsync(clerk, new PlaceOrder("A-1", "pen", 1));
        await _GetAsync(clerk, order.Id, AbortToken); // the cache holds the owner's view

        await TenantIsolationHttpAssertions.ShouldAnswerNotFoundAcrossTenantsAsync(
            stranger,
            $"/orders/{order.Id}",
            $"/orders/{Guid.NewGuid()}",
            cancellationToken: AbortToken
        );

        using var response = await stranger.GetAsync($"/orders/{order.Id}", AbortToken);
        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.NotFound,
            OrderErrors.Codes.NotFound,
            cancellationToken: AbortToken
        );
    }

    #endregion

    [Fact]
    public async Task should_apply_the_limit_of_the_tenant_that_set_it()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
        using var stranger = await fixture.CreateClerkAsync($"{_tenant}-other", AbortToken);
        await App.ExecuteScopeAsync(
            services =>
                services
                    .GetRequiredService<ISettingManager>()
                    .SetForTenantAndCommitAsync(OrderSettings.MaxQuantity, 5, _tenant, AbortToken),
            _tenant
        );

        using var refused = await clerk.PostAsJsonAsync("/orders", new PlaceOrder("A-1", "pen", 6), AbortToken);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            refused,
            HttpStatusCode.UnprocessableEntity,
            OrderErrors.Codes.QuantityOverLimit,
            "quantity",
            AbortToken
        );
        await _PlaceAsync(stranger, new PlaceOrder("A-1", "pen", 6));
    }

    [Fact]
    public async Task should_drop_the_cached_order_when_the_job_runs_again()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
        var order = await _PlaceAsync(clerk, new PlaceOrder("A-1", "pen", 1));
        await _WaitUntilConfirmedAsync(order.Id);
        await Eventually.UntilAsync(
            async ct =>
                await _CountJobsAsync(
                    new JobRunQuery { Kind = JobRunKind.TimeJob, Statuses = [JobStatus.Succeeded] },
                    ct
                ) > 0,
            cancellationToken: AbortToken
        );

        await App.ExecuteScopeAsync(
            async services =>
            {
                await services
                    .GetRequiredService<ICache>()
                    .UpsertAsync(
                        OrderCache.View,
                        (_tenant, order.Id),
                        order with
                        {
                            IsConfirmed = false,
                        },
                        TimeSpan.FromMinutes(5),
                        AbortToken
                    );
                await services
                    .GetRequiredService<IJobScheduler>()
                    .EnqueueAsync(new ConfirmOrderArgs(order.Id), AbortToken);
            },
            _tenant
        );

        await Eventually.UntilAsync(
            async ct => (await _GetAsync(clerk, order.Id, ct)).IsConfirmed,
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_refuse_to_overwrite_a_count_that_another_message_changed()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
        var order = await _PlaceAsync(clerk, new PlaceOrder("A-1", "pen", 1));
        await Messages.WaitForConsumedAsync<OrderPlaced>(x => x.OrderId == order.Id, cancellationToken: AbortToken);

        var act = () =>
            _ReadAsync(async slower =>
            {
                var stale = await slower.ProductSales.SingleAsync(AbortToken);
                await _ReadAsync(async faster =>
                {
                    (await faster.ProductSales.SingleAsync(AbortToken)).Quantity += 10;
                    return await faster.SaveChangesAsync(AbortToken);
                });
                stale.Quantity += 100;
                return await slower.SaveChangesAsync(AbortToken);
            });

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await _ReadAsync(db => db.ProductSales.SingleAsync(AbortToken))).Quantity.Should().Be(11);
    }

    [Fact]
    public async Task should_answer_in_the_language_of_the_request()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);
        clerk.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ar");

        using var response = await clerk.GetAsync($"/orders/{Guid.NewGuid()}", AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var problem = await response.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>(AbortToken);
        problem!.Detail.Should().Be("الطلب غير موجود.");
    }

    [Fact]
    public async Task should_refuse_an_invalid_order()
    {
        using var clerk = await fixture.CreateClerkAsync(_tenant, AbortToken);

        using var response = await clerk.PostAsJsonAsync("/orders", new PlaceOrder("", "pen", 1), AbortToken);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.UnprocessableEntity,
            "g:must_be_not_empty",
            "reference",
            AbortToken
        );
    }

    [Fact]
    public async Task should_refuse_a_caller_without_the_permission_or_the_tenant()
    {
        using var visitor = fixture.CreateClient(_tenant);
        // This caller holds the permission outside any tenant, so only the tenant requirement can refuse the call.
        using var homeless = await fixture.CreateClerkAsync(tenantId: null, AbortToken);
        using var anonymous = App.CreateClient();
        var uri = new Uri($"/orders/{Guid.NewGuid()}", UriKind.Relative);

        using var withoutPermission = await visitor.GetAsync(uri, AbortToken);
        using var withoutTenant = await homeless.GetAsync(uri, AbortToken);
        using var withoutToken = await anonymous.GetAsync(uri, AbortToken);

        withoutPermission.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            withoutTenant,
            HttpStatusCode.Forbidden,
            "g:tenant_required",
            cancellationToken: AbortToken
        );
        withoutToken.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    #region endpoint-test
    [Fact]
    public async Task should_declare_what_every_endpoint_needs()
    {
        // The host's own OpenAPI document and static files are behind its fallback policy.
        await EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(App.Services, options =>
            options.Exclude = endpoint =>
                endpoint.Metadata.GetMetadata<StaticAssetDescriptor>() is not null
                || endpoint is RouteEndpoint { RoutePattern.RawText: "/openapi/{documentName}.json" or "{**path:file}" }
        );
        EndpointAssertions.ShouldBeValid(App.Services, options =>
            options
                .RequireValidators(typeof(PlaceOrder).Assembly)
                .AllowWithoutValidator(typeof(GetOrder))
                .RequireErrorCodes(typeof(OrderErrors).Assembly)
        );
    }

    #endregion

    private async Task<OrderView> _PlaceAsync(HttpClient client, PlaceOrder order)
    {
        using var response = await client.PostAsJsonAsync("/orders", order, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(AbortToken));

        return (await response.Content.ReadFromJsonAsync<OrderView>(AbortToken))!;
    }

    private static async Task<OrderView> _GetAsync(HttpClient client, Guid id, CancellationToken cancellationToken) =>
        (await client.GetFromJsonAsync<OrderView>($"/orders/{id}", cancellationToken))!;

    private Task _WaitUntilConfirmedAsync(Guid id) =>
        Eventually.UntilAsync(
            ct => _ReadAsync(db => db.Orders.AnyAsync(x => x.Id == id && x.IsConfirmed, ct)),
            cancellationToken: AbortToken
        );

    private Task<int> _CountJobsAsync(JobRunQuery query, CancellationToken cancellationToken) =>
        App.ExecuteScopeAsync(
            async services =>
            {
                var inspector = services.GetRequiredService<IJobInspector>();

                return (await inspector.CountRunsAsync(query, cancellationToken: cancellationToken)).Count;
            },
            _tenant
        );

    private Task<T> _ReadAsync<T>(Func<ShopDbContext, Task<T>> read) =>
        App.ExecuteScopeAsync(services => read(services.GetRequiredService<ShopDbContext>()), _tenant);
}
