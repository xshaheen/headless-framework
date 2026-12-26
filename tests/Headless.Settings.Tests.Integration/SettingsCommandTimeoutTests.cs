// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tests.TestSetup;

namespace Tests;

/// <summary>
/// The EF setting stores on a context whose application turned on <c>EnableRetryOnFailure</c>: EF's strategy repeats a
/// transient fault, but no store statement that ran past its timeout.
/// </summary>
public sealed class SettingsCommandTimeoutTests(SettingsTestFixture fixture) : SettingsTestBase(fixture)
{
    private readonly SettingValueRecord _stored = _Record("Name");

    [Theory]
    [InlineData("find")]
    [InlineData("find-all")]
    [InlineData("list-names")]
    [InlineData("list")]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("save")]
    public Task should_send_a_value_statement_that_ran_past_its_timeout_once(string operation)
    {
        return _AssertSentOnceAsync(
            services => services.GetRequiredService<ISettingValueRecordRepository>().InsertAsync(_stored, AbortToken),
            services =>
            {
                var repository = services.GetRequiredService<ISettingValueRecordRepository>();

                return operation switch
                {
                    "find" => repository.FindAsync("Name", "Tenant", "t1", AbortToken),
                    "find-all" => repository.FindAllAsync("Name", "Tenant", "t1", AbortToken),
                    "list-names" => repository.GetListAsync(["Name"], "Tenant", "t1", AbortToken),
                    "list" => repository.GetListAsync("Tenant", "t1", AbortToken),
                    "insert" => repository.InsertAsync(_Record("Other"), AbortToken),
                    "update" => repository.UpdateAsync(_stored, AbortToken),
                    "delete" => repository.DeleteAsync([_stored], AbortToken),
                    "save" => repository.SaveAsync([_Record("Other")], [_stored], [], AbortToken),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, message: null),
                };
            }
        );
    }

    [Theory]
    [InlineData("list")]
    [InlineData("save")]
    public Task should_send_a_definition_statement_that_ran_past_its_timeout_once(string operation)
    {
        return _AssertSentOnceAsync(
            _ => Task.CompletedTask,
            services =>
            {
                var repository = services.GetRequiredService<ISettingDefinitionRecordRepository>();

                return operation switch
                {
                    "list" => repository.GetListAsync(AbortToken),
                    "save" => repository.SaveAsync(
                        [
                            new SettingDefinitionRecord(
                                Guid.NewGuid(),
                                "Name",
                                "Name",
                                null,
                                null,
                                null,
                                isVisibleToClients: false,
                                isInherited: false,
                                isEncrypted: false,
                                SettingScope.User
                            ),
                        ],
                        [],
                        [],
                        AbortToken
                    ),
                    _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, message: null),
                };
            }
        );
    }

    private static SettingValueRecord _Record(string name) => new(Guid.NewGuid(), name, "value", "Tenant", "t1");

    private async Task _AssertSentOnceAsync(
        Func<IServiceProvider, Task> prepare,
        Func<IServiceProvider, Task> operation
    )
    {
        await Fixture.ResetAsync();
        var interceptor = new CommandTimeoutInterceptor(timeout => new NpgsqlException("Reading failed", timeout));
        using var host = CreateHost(builder =>
            builder.Services.ConfigureDbContext<SettingsTestDbContext>(options =>
                options.UseNpgsql(npgsql => npgsql.EnableRetryOnFailure()).AddInterceptors(interceptor)
            )
        );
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
