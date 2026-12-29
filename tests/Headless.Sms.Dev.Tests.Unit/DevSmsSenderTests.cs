// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sms;
using Headless.Sms.Dev;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class DevSmsSenderTests : TestBase
{
    [Fact]
    public async Task should_append_the_message_to_the_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sms-dev-{Guid.NewGuid():N}.txt");
        using var sender = new DevSmsSender(
            new DevSmsOptions { FilePath = path },
            new SmsCaptureStore(500, TimeProvider.System)
        );

        try
        {
            var result = await sender.SendAsync(SmsRequests.Single(text: "hello dev", messageId: "id-1"), AbortToken);
            result.Success.Should().BeTrue();
            var contents = await File.ReadAllTextAsync(path, AbortToken);
            contents.Should().Contain("hello dev").And.Contain("id-1");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task should_create_the_missing_parent_folder_when_sending()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sms-dev-{Guid.NewGuid():N}");
        var path = Path.Combine(root, "nested", "sms.log");
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup => setup.UseDevelopment(path));
        await using var provider = services.BuildServiceProvider();
        var sender = provider.GetRequiredService<ISmsSender>();
        Directory.Exists(root).Should().BeFalse("registration must not touch the disk");

        try
        {
            var first = await sender.SendAsync(SmsRequests.Single(text: "first body"), AbortToken);
            var second = await sender.SendAsync(SmsRequests.Single(text: "second body"), AbortToken);

            first.Success.Should().BeTrue();
            second.Success.Should().BeTrue();
            var contents = await File.ReadAllTextAsync(path, AbortToken);
            contents.Should().Contain("first body").And.Contain("second body");
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task should_append_to_a_relative_path_without_a_folder()
    {
        var path = $"sms-dev-{Guid.NewGuid():N}.txt";
        using var sender = new DevSmsSender(
            new DevSmsOptions { FilePath = path },
            new SmsCaptureStore(500, TimeProvider.System)
        );

        try
        {
            var result = await sender.SendAsync(SmsRequests.Single(text: "relative body"), AbortToken);

            result.Success.Should().BeTrue();
            var contents = await File.ReadAllTextAsync(path, AbortToken);
            contents.Should().Contain("relative body");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task should_append_a_bulk_message_for_every_recipient()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sms-dev-{Guid.NewGuid():N}.txt");
        using var sender = new DevSmsSender(
            new DevSmsOptions { FilePath = path },
            new SmsCaptureStore(500, TimeProvider.System)
        );

        try
        {
            var response = await sender.SendBulkAsync(
                SmsRequests.Bulk("bulk dev", (20, "1001"), (20, "1002")),
                AbortToken
            );

            response.AllSucceeded.Should().BeTrue();
            response.Results.Should().HaveCount(2);
            var contents = await File.ReadAllTextAsync(path, AbortToken);
            contents.Should().Contain("bulk dev").And.Contain("201001").And.Contain("201002");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task should_append_typed_properties_to_the_file()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sms-dev-{Guid.NewGuid():N}.txt");
        using var sender = new DevSmsSender(
            new DevSmsOptions { FilePath = path },
            new SmsCaptureStore(500, TimeProvider.System)
        );
        var request = new SendSingleSmsRequest
        {
            Destination = new SmsRequestDestination(20, "1001"),
            Text = "otp",
            Properties = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["count"] = 42,
                ["isOtp"] = true,
                ["template"] = "login",
                ["amount"] = 12.5m,
                ["undefined"] = default(JsonElement),
            },
        };

        try
        {
            var result = await sender.SendAsync(request, AbortToken);

            result.Success.Should().BeTrue();
            var contents = await File.ReadAllTextAsync(path, AbortToken);
            contents
                .Should()
                .Contain("Properties: ")
                .And.Contain("\"count\":42")
                .And.Contain("\"isOtp\":true")
                .And.Contain("\"template\":\"login\"")
                .And.Contain("\"undefined\":null");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task should_serialize_concurrent_appends_across_named_senders_sharing_a_file_path()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sms-dev-{Guid.NewGuid():N}.txt");
        var nonCanonicalPath = Path.Combine(Path.GetDirectoryName(path)!, ".", Path.GetFileName(path));
        var services = new ServiceCollection();
        services.AddHeadlessSms(setup =>
        {
            setup.UseDevelopment(path);
            setup.AddNamed("otp", instance => instance.UseDevelopment(nonCanonicalPath));
        });
        await using var provider = services.BuildServiceProvider();
        var defaultSender = provider.GetRequiredService<ISmsSender>();
        var namedSender = provider.GetRequiredKeyedService<ISmsSender>("otp");

        try
        {
            var defaultBody = new string('A', 32_768);
            var namedBody = new string('B', 32_768);
            using var gate = new ManualResetEventSlim(false);

            var tasks = Enumerable
                .Range(0, 20)
                .SelectMany(static i => new[] { (IsDefault: true, Index: i), (IsDefault: false, Index: i) })
                .Select(item =>
                    Task.Run(
                        async () =>
                        {
                            gate.Wait(AbortToken);
                            var sender = item.IsDefault ? defaultSender : namedSender;
                            var body = item.IsDefault ? defaultBody : namedBody;

                            return await sender.SendAsync(SmsRequests.Single(text: body), AbortToken);
                        },
                        AbortToken
                    )
                )
                .ToArray();

            gate.Set();
            var results = await Task.WhenAll(tasks);

            results.Should().AllSatisfy(r => r.Success.Should().BeTrue());
            var contents = await File.ReadAllTextAsync(path, AbortToken);
            var blocks = contents.Split(
                "--------------------",
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            );
            blocks.Should().HaveCount(40);
            blocks
                .Should()
                .AllSatisfy(block =>
                {
                    var expectedText = block.Contains(defaultBody, StringComparison.Ordinal) ? defaultBody : namedBody;
                    block.Should().EndWith($"Text: {expectedText}");
                });
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task should_reject_a_bulk_request_with_a_null_destination_element()
    {
        var store = new SmsCaptureStore(500, TimeProvider.System);
        using var sender = new DevSmsSender(new DevSmsOptions(), store);
        var request = new SendBulkSmsRequest
        {
            Destinations = [new SmsRequestDestination(20, "1001"), null!],
            Text = "Hello world",
        };

        var act = async () => await sender.SendBulkAsync(request, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("request");
        store.Count.Should().Be(0);
    }
}

public sealed class NoopSmsSenderTests : TestBase
{
    [Fact]
    public async Task should_report_success()
    {
        var result = await new NoopSmsSender().SendAsync(SmsRequests.Single(), AbortToken);
        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_a_null_single_request()
    {
        var act = async () => await new NoopSmsSender().SendAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_reject_a_single_request_without_destination()
    {
        var request = new SendSingleSmsRequest { Destination = null!, Text = "Hello world" };

        var act = async () => await new NoopSmsSender().SendAsync(request);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_reject_a_single_request_with_an_empty_body()
    {
        var act = async () => await new NoopSmsSender().SendAsync(SmsRequests.Single(text: ""));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_report_bulk_success()
    {
        var sender = new NoopSmsSender();
        var response = await sender.SendBulkAsync(SmsRequests.Bulk("Hello world", (20, "1001")), AbortToken);

        response.AllSucceeded.Should().BeTrue();
        response.Results.Should().ContainSingle();
    }

    [Fact]
    public async Task should_reject_a_bulk_request_with_an_empty_body()
    {
        var request = SmsRequests.Bulk("", (20, "1001"));

        var act = async () => await new NoopSmsSender().SendBulkAsync(request);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_reject_a_bulk_request_without_destinations()
    {
        var request = new SendBulkSmsRequest { Destinations = null!, Text = "Hello world" };

        var act = async () => await new NoopSmsSender().SendBulkAsync(request);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_reject_a_bulk_request_with_a_null_destination_element()
    {
        var request = new SendBulkSmsRequest
        {
            Destinations = [new SmsRequestDestination(20, "1001"), null!],
            Text = "Hello world",
        };

        var act = async () => await new NoopSmsSender().SendBulkAsync(request, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("request");
    }

    [Fact]
    public async Task should_honor_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => await new NoopSmsSender().SendAsync(SmsRequests.Single(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_honor_bulk_cancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () =>
            await new NoopSmsSender().SendBulkAsync(SmsRequests.Bulk("Hello world", (20, "1001")), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
