// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Headless.Sequences;
using Headless.Sequences.PostgreSql;
using Headless.Sequences.Sqlite;
using Headless.Sequences.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SequencesSetupTests : TestBase
{
    [Fact]
    public void should_name_the_provider_calls_when_no_provider_is_chosen()
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessSequences(static _ => { });

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*`UsePostgreSql`, `UseSqlServer`, or `UseSqlite`*");
    }

    [Fact]
    public void should_refuse_two_providers()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessSequences(setup =>
            {
                setup.RegisterExtension(new FakeProvider());
                setup.RegisterExtension(new FakeProvider());
            });

        act.Should().Throw<InvalidOperationException>().WithMessage("*Multiple storage providers*");
    }

    [Fact]
    public void should_refuse_a_second_registration()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessSequences(static setup => setup.RegisterExtension(new FakeProvider()));

        // when
        var act = () => services.AddHeadlessSequences(static setup => setup.RegisterExtension(new FakeProvider()));

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*Multiple storage providers*");
    }

    [Fact]
    public void should_register_the_generator_and_the_unit_feature_as_singletons()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddHeadlessSequences(static setup => setup.RegisterExtension(new FakeProvider()));

        // then — a unit-of-work feature must be a singleton, or GetFeature refuses it
        services
            .Should()
            .ContainSingle(d => d.ServiceType == typeof(IUnitOfWorkSequences))
            .Which.Lifetime.Should()
            .Be(ServiceLifetime.Singleton);
        services
            .Should()
            .ContainSingle(d => d.ServiceType == typeof(ISequenceGenerator))
            .Which.Lifetime.Should()
            .Be(ServiceLifetime.Singleton);
    }

    [Fact]
    public async Task should_follow_a_tenant_change_without_other_tenancy_registration()
    {
        // given
        var store = Substitute.For<ISequenceStore>();
        var services = new ServiceCollection();
        services.AddHeadlessSequences(setup => setup.RegisterExtension(new FakeProvider(store)));
        await using var provider = services.BuildServiceProvider();
        var generator = provider.GetRequiredService<ISequenceGenerator>();
        var tenant = provider.GetRequiredService<ICurrentTenant>();

        // when
        using (tenant.Change("t1"))
        {
            await generator.NextAsync("receipt", cancellationToken: AbortToken);
        }

        // then
        await store.Received(1).IncrementAsync(new SequenceKey("t1", "receipt", ""), 1, 1, AbortToken);
    }

    [Fact]
    public async Task should_apply_builder_policies_in_call_order()
    {
        // given
        var store = Substitute.For<ISequenceStore>();
        var services = new ServiceCollection();
        services.AddHeadlessSequences(setup =>
        {
            setup.RegisterExtension(new FakeProvider(store));
            setup.DefaultPolicy(new SequencePolicy { Start = 5 });
            setup.Policy("invoice", new SequencePolicy { Step = 2 });
            setup.Policy("invoice", new SequencePolicy { Step = 3 });
        });
        await using var provider = services.BuildServiceProvider();
        var generator = provider.GetRequiredService<ISequenceGenerator>();

        // when
        await generator.NextAsync("receipt", cancellationToken: AbortToken);
        await generator.NextAsync("invoice", cancellationToken: AbortToken);

        // then
        await store.Received(1).IncrementAsync(new SequenceKey("", "receipt", ""), 5, 1, AbortToken);
        await store.Received(1).IncrementAsync(new SequenceKey("", "invoice", ""), 1, 3, AbortToken);
    }

    [Fact]
    public void should_apply_option_configurations_in_call_order()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Sequences:MaxCachedBlocks"] = "30",
                    ["Headless:Sequences:DefaultPolicy:Step"] = "7",
                    ["Custom:Sequences:DefaultPolicy:Step"] = "9",
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton(new BlockFactor(2));

        // when
        services.AddHeadlessSequences(setup =>
        {
            setup.RegisterExtension(new FakeProvider());
            setup.ConfigureOptions(static o => o.MaxCachedBlocks = 20);
            setup.ConfigureOptions();
            setup.ConfigureOptions(static o => o.MaxCachedBlocks += 1);
            setup.ConfigureOptions(configuration.GetSection("Custom:Sequences"));
            setup.ConfigureOptions(static (o, sp) => o.MaxCachedBlocks *= sp.GetRequiredService<BlockFactor>().Value);
        });
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SequencesOptions>>().Value;

        // then - each call starts from the value the call before it left
        options.MaxCachedBlocks.Should().Be(62);
        options.DefaultPolicy.Step.Should().Be(9);
    }

    [Fact]
    public void should_leave_a_registered_policy_object_unchanged_when_a_section_binds_later()
    {
        // given
        var policy = new SequencePolicy { Step = 2 };
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["DefaultPolicy:Start"] = "7",
                    ["Policies:invoice:Start"] = "100",
                }
            )
            .Build();

        // when
        var options = _Options(setup =>
        {
            setup.DefaultPolicy(policy);
            setup.Policy("invoice", policy);
            setup.Policy("receipt", policy);
            setup.ConfigureOptions(section);
        }).Value;

        // then
        options.DefaultPolicy.Should().Be(new SequencePolicy { Start = 7, Step = 2 });
        options.Policies["invoice"].Should().Be(new SequencePolicy { Start = 100, Step = 2 });
        options.Policies["receipt"].Should().Be(new SequencePolicy { Step = 2 });
        policy.Should().Be(new SequencePolicy { Step = 2 });
    }

    [Fact]
    public void should_leave_a_policy_object_set_in_a_delegate_unchanged_when_a_section_binds_later()
    {
        // given
        var policy = new SequencePolicy { Step = 2 };
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>(StringComparer.Ordinal)
                    {
                        ["Headless:Sequences:DefaultPolicy:Start"] = "7",
                        ["Headless:Sequences:Policies:invoice:Start"] = "100",
                    }
                )
                .Build()
        );

        // when
        services.AddHeadlessSequences(setup =>
        {
            setup.RegisterExtension(new FakeProvider());
            setup.ConfigureOptions(o =>
            {
                o.DefaultPolicy = policy;
                o.Policies["invoice"] = policy;
                o.Policies["receipt"] = policy;
            });
            setup.ConfigureOptions();
        });
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<SequencesOptions>>().Value;

        // then
        options.DefaultPolicy.Should().Be(new SequencePolicy { Start = 7, Step = 2 });
        options.Policies["invoice"].Should().Be(new SequencePolicy { Start = 100, Step = 2 });
        options.Policies["receipt"].Should().Be(new SequencePolicy { Step = 2 });
        policy.Should().Be(new SequencePolicy { Step = 2 });
    }

    [Fact]
    public void should_report_a_missing_policy_when_a_section_binds_later()
    {
        // given
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["MaxCachedBlocks"] = "30" }
            )
            .Build();

        // when
        var options = _Options(setup =>
        {
            setup.ConfigureOptions(static o =>
            {
                o.DefaultPolicy = null!;
                o.Policies["invoice"] = null!;
            });
            setup.ConfigureOptions(section);
        });

        // then
        options
            .Invoking(x => x.Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(static f => f.Contains("DefaultPolicy", StringComparison.Ordinal))
            .And.Contain(static f => f.Contains("Policies[0].Value", StringComparison.Ordinal));
    }

    [Fact]
    public void should_keep_a_time_zone_set_in_code_when_a_section_binds_later()
    {
        // given
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test/Zone", TimeSpan.FromHours(3), "Test zone", "Test zone");
        var section = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["DefaultPolicy:TimeZone"] = "Africa/Cairo",
                    ["Policies:invoice:TimeZone"] = "Africa/Cairo",
                    ["Policies:invoice:Step"] = "2",
                }
            )
            .Build();

        // when
        var options = _Options(setup =>
        {
            setup.DefaultPolicy(new SequencePolicy { TimeZone = zone });
            setup.Policy("invoice", new SequencePolicy { TimeZone = zone });
            setup.ConfigureOptions(section);
        }).Value;

        // then
        options.DefaultPolicy.Should().Be(new SequencePolicy { TimeZone = zone });
        options.Policies["invoice"].Should().Be(new SequencePolicy { Step = 2, TimeZone = zone });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_default_policy_step_that_is_not_positive(long step)
    {
        var options = _Options(setup => setup.DefaultPolicy(new SequencePolicy { Step = step }));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*Step*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_registered_policy_step_that_is_not_positive(long step)
    {
        var options = _Options(setup => setup.Policy("invoice", new SequencePolicy { Step = step }));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*Step*");
    }

    [Theory]
    [InlineData(SequenceMode.GapFree)]
    [InlineData(SequenceMode.Reported)]
    public void should_reject_a_block_size_above_one_on_a_non_fast_policy(SequenceMode mode)
    {
        var options = _Options(setup => setup.Policy("invoice", new SequencePolicy { Mode = mode, BlockSize = 50 }));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*BlockSize*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_block_size_below_one(int blockSize)
    {
        var options = _Options(setup => setup.DefaultPolicy(new SequencePolicy { BlockSize = blockSize }));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*Block Size*");
    }

    [Fact]
    public void should_reject_a_max_cached_blocks_below_one()
    {
        var options = _Options(setup => setup.ConfigureOptions(o => o.MaxCachedBlocks = 0));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*Max Cached Blocks*");
    }

    [Fact]
    public void should_accept_a_block_size_on_a_fast_policy()
    {
        var options = _Options(setup => setup.Policy("receipt", new SequencePolicy { BlockSize = 50 }));

        options.Value.Policies["receipt"].BlockSize.Should().Be(50);
    }

    [Fact]
    public void should_reject_an_over_length_name_added_through_options()
    {
        var name = new string('n', SequenceFieldLimits.NameMaxLength + 1);

        var options = _Options(setup => setup.ConfigureOptions(o => o.Policies[name] = new SequencePolicy()));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_accept_valid_policies()
    {
        var options = _Options(setup =>
            setup.Policy(
                "invoice",
                new SequencePolicy
                {
                    Start = 0,
                    Step = 5,
                    Mode = SequenceMode.GapFree,
                }
            )
        );

        options.Value.Policies["invoice"].Mode.Should().Be(SequenceMode.GapFree);
    }

    [Theory]
    [InlineData(" invoice")]
    [InlineData("invoice ")]
    [InlineData("inv\0oice")]
    public void should_reject_a_name_no_provider_keeps_unchanged_added_through_options(string name)
    {
        var options = _Options(setup => setup.ConfigureOptions(o => o.Policies[name] = new SequencePolicy()));

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("invoice ")]
    [InlineData(" invoice")]
    [InlineData("inv\0oice")]
    public void should_refuse_a_blank_or_unportable_policy_name_at_the_builder(string name)
    {
        var act = () =>
            new ServiceCollection().AddHeadlessSequences(setup =>
            {
                setup.RegisterExtension(new FakeProvider());
                setup.Policy(name, new SequencePolicy());
            });

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(long.MinValue, 1)]
    [InlineData(long.MinValue + 4, 5)]
    public void should_reject_a_reported_policy_whose_baseline_underflows_int64_min(long start, long step)
    {
        var options = _Options(setup =>
            setup.Policy(
                "pos",
                new SequencePolicy
                {
                    Mode = SequenceMode.Reported,
                    Start = start,
                    Step = step,
                }
            )
        );

        options.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*Start*");
    }

    [Fact]
    public void should_accept_a_reported_policy_at_the_lowest_representable_baseline()
    {
        var options = _Options(setup =>
            setup.Policy(
                "pos",
                new SequencePolicy
                {
                    Mode = SequenceMode.Reported,
                    Start = long.MinValue + 1,
                    Step = 1,
                }
            )
        );

        options.Value.Policies["pos"].Start.Should().Be(long.MinValue + 1);
    }

    [Fact]
    public void should_reject_relational_table_names_whose_primary_key_exceeds_postgresql_limit()
    {
        var tooLong = new string('s', 61); // pk_ + 61 = 64 bytes > 63
        var atLimit = new string('s', 60); // pk_ + 60 = 63 bytes

        var pgTooLong = new ServiceCollection()
            .AddHeadlessSequences(s =>
                s.UsePostgreSql(o =>
                {
                    o.ConnectionString = "Host=localhost;Database=app";
                    o.TableName = tooLong;
                })
            )
            .BuildServiceProvider()
            .GetRequiredService<IOptions<PostgreSqlSequencesOptions>>();
        var mssqlTooLong = new ServiceCollection()
            .AddHeadlessSequences(s =>
                s.UseSqlServer(o =>
                {
                    o.ConnectionString = "Server=localhost;Database=app";
                    o.TableName = tooLong;
                })
            )
            .BuildServiceProvider()
            .GetRequiredService<IOptions<SqlServerSequencesOptions>>();
        var sqliteTooLong = new ServiceCollection()
            .AddHeadlessSequences(s =>
                s.UseSqlite(o =>
                {
                    o.ConnectionString = "Data Source=app.db";
                    o.TableName = tooLong;
                })
            )
            .BuildServiceProvider()
            .GetRequiredService<IOptions<SqliteSequencesOptions>>();

        var pgAtLimit = new ServiceCollection()
            .AddHeadlessSequences(s =>
                s.UsePostgreSql(o =>
                {
                    o.ConnectionString = "Host=localhost;Database=app";
                    o.TableName = atLimit;
                })
            )
            .BuildServiceProvider()
            .GetRequiredService<IOptions<PostgreSqlSequencesOptions>>();

        pgTooLong.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*63 bytes*");
        mssqlTooLong.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*63 bytes*");
        sqliteTooLong.Invoking(x => x.Value).Should().Throw<OptionsValidationException>().WithMessage("*63 bytes*");
        pgAtLimit.Value.TableName.Should().Be(atLimit);
    }

    private static IOptions<SequencesOptions> _Options(Action<HeadlessSequencesSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddHeadlessSequences(setup =>
        {
            setup.RegisterExtension(new FakeProvider());
            configure(setup);
        });

        return services.BuildServiceProvider().GetRequiredService<IOptions<SequencesOptions>>();
    }

    private sealed record BlockFactor(int Value);

    private sealed class FakeProvider(ISequenceStore? store = null) : ISequencesProviderOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(store ?? Substitute.For<ISequenceStore>());
        }
    }
}
