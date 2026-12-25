// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Headless.Permissions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tests.TestSetup;

namespace Tests;

/// <summary>
/// The EF permission stores on a context whose application turned on <c>EnableRetryOnFailure</c>: EF's strategy repeats a
/// transient fault, but no store statement that ran past its timeout.
/// </summary>
public sealed class PermissionsCommandTimeoutTests(PermissionsTestFixture fixture) : PermissionsTestBase(fixture)
{
    private readonly PermissionGrantRecord _stored = _Record("Name");

    [Theory]
    [InlineData("find")]
    [InlineData("list")]
    [InlineData("list-keys")]
    [InlineData("list-prefix")]
    [InlineData("list-names")]
    [InlineData("list-names-keys")]
    [InlineData("insert")]
    [InlineData("insert-many")]
    [InlineData("delete")]
    [InlineData("delete-many")]
    [InlineData("save")]
    public Task should_send_a_grant_statement_that_ran_past_its_timeout_once(string operation)
    {
        return _AssertSentOnceAsync(
            services => services.GetRequiredService<IPermissionGrantRepository>().InsertAsync(_stored, AbortToken),
            services =>
            {
                var repository = services.GetRequiredService<IPermissionGrantRepository>();

                return operation switch
                {
                    "find" => repository.FindAsync("Name", "User", "u1", AbortToken),
                    "list" => repository.GetListAsync("User", "u1", AbortToken),
                    "list-keys" => repository.GetListAsync("User", (string[])["u1"], AbortToken),
                    "list-prefix" => repository.GetListByProviderKeyPrefixAsync("User", "u", AbortToken),
                    "list-names" => repository.GetListAsync(["Name"], "User", "u1", AbortToken),
                    "list-names-keys" => repository.GetListAsync(["Name"], "User", (string[])["u1"], AbortToken),
                    "insert" => repository.InsertAsync(_Record("Other"), AbortToken),
                    "insert-many" => repository.InsertManyAsync([_Record("Other")], AbortToken),
                    "delete" => repository.DeleteAsync(_stored, AbortToken),
                    "delete-many" => repository.DeleteManyAsync([_stored], AbortToken),
                    "save" => repository.SaveAsync([_Record("Other")], [_stored], AbortToken),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, message: null),
                };
            }
        );
    }

    [Theory]
    [InlineData("groups")]
    [InlineData("permissions")]
    [InlineData("save")]
    public Task should_send_a_definition_statement_that_ran_past_its_timeout_once(string operation)
    {
        return _AssertSentOnceAsync(
            _ => Task.CompletedTask,
            services =>
            {
                var repository = services.GetRequiredService<IPermissionDefinitionRecordRepository>();

                return operation switch
                {
                    "groups" => repository.GetGroupsListAsync(AbortToken),
                    "permissions" => repository.GetPermissionsListAsync(AbortToken),
                    "save" => repository.SaveAsync(
                        [new PermissionGroupDefinitionRecord(Guid.NewGuid(), "Group", "Group")],
                        [],
                        [],
                        [],
                        [],
                        [],
                        AbortToken
                    ),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, message: null),
                };
            }
        );
    }

    private static PermissionGrantRecord _Record(string name) =>
        new(Guid.NewGuid(), name, "User", "u1", isGranted: true, "t1");

    private async Task _AssertSentOnceAsync(
        Func<IServiceProvider, Task> prepare,
        Func<IServiceProvider, Task> operation
    )
    {
        await Fixture.ResetAsync();
        var interceptor = new CommandTimeoutInterceptor(timeout => new NpgsqlException("Reading failed", timeout));
        using var host = CreateHost(builder =>
            builder.Services.ConfigureDbContext<PermissionsTestDbContext>(options =>
                options.UseNpgsql(npgsql => npgsql.EnableRetryOnFailure()).AddInterceptors(interceptor)
            )
        );
        host.Services.GetRequiredService<ICurrentTenant>().Id.Returns("t1");
        await using var scope = host.Services.CreateAsyncScope();
        await prepare(scope.ServiceProvider);

        // when
        interceptor.Arm();
        var act = () => operation(scope.ServiceProvider);

        // then
        (await act.Should().ThrowAsync<Exception>()).Which.GetBaseException().Should().BeOfType<TimeoutException>();
        interceptor.Commands.Should().Be(1);
    }
}
