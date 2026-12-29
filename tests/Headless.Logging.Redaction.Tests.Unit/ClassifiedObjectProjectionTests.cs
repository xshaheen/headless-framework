// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Headless.Logging;
using Headless.Logging.Internal;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed partial class ClassifiedObjectProjectionTests : TestBase
{
    private const string _Email = "jane@example.test";

    private const BindingFlags _DeclaredPublic =
        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    [Fact]
    public void should_redact_a_classified_member_of_a_captured_record_in_text_and_properties()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {@Customer}", new Customer(_Email, "gold"));

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Saw Customer { Email = *****, Tier = gold }");
        entry["@Customer"].Should().Be("Customer { Email = *****, Tier = gold }");
    }

    [Fact]
    public void should_project_a_record_logged_without_the_capture_prefix()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {Customer}", new Customer(_Email, "gold"));

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Saw Customer { Email = *****, Tier = gold }");
        entry["Customer"].Should().Be("Customer { Email = *****, Tier = gold }");
    }

    [Fact]
    public void should_pass_an_object_without_classified_members_through_as_the_same_instance()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var order = new Order(42, "open");

        // when
        _Logger(provider).LogInformation("Placed {@Order}", order);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry["@Order"].Should().BeSameAs(order);
        entry.Message.Should().Be("Placed Order { Id = 42, State = open }");
    }

    [Fact]
    public void should_redact_a_classified_member_nested_in_another_record()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Got {@Envelope}", new Envelope("e-1", new Customer(_Email, "gold")));

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Got Envelope { Id = e-1, Payload = Customer { Email = *****, Tier = gold } }");
        entry.Message.Should().NotContain(_Email);
    }

    [Fact]
    public void should_redact_each_element_of_a_logged_collection()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        List<Customer> customers = [new(_Email, "gold"), new("bob@example.test", "silver")];

        // when
        _Logger(provider).LogInformation("Batch {Customers}", customers);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry
            .Message.Should()
            .Be("Batch Customer { Email = *****, Tier = gold }, Customer { Email = *****, Tier = silver }");
        entry.Message.Should().NotContain("example.test");
    }

    [Fact]
    public void should_redact_a_whole_value_whose_type_is_classified()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Mail to {Address}", new MailAddress(_Email));

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Mail to *****");
        entry["Address"].Should().Be("*****");
    }

    [Fact]
    public void should_print_a_throwing_member_as_the_exception_type_without_failing_the_call()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {@Holder}", new ThrowingHolder { Email = _Email });

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry["@Holder"]
            .Should()
            .Be(
                "ThrowingHolder { Email = *****, Broken = The property accessor threw an exception: InvalidOperationException }"
            );
    }

    [Fact]
    public void should_print_only_the_type_name_of_a_class_whose_to_string_may_show_a_classified_member()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {Contact}", new Contact { Email = _Email });

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Saw " + typeof(Contact));
        entry["Contact"].Should().Be(typeof(Contact).ToString());
    }

    [Fact]
    public void should_check_a_member_declared_as_object_by_the_value_it_holds()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Got {@Box}", new Box(new Customer(_Email, "gold")));
        _Logger(provider).LogInformation("Got {@Box}", new Box(7));

        // then
        sink.Entries.Select(e => e.Message)
            .Should()
            .Equal("Got Box { Value = Customer { Email = *****, Tier = gold } }", "Got Box { Value = 7 }");
    }

    [Fact]
    public void should_redact_a_classified_parameter_and_an_object_in_one_logger_message()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        LogSignup(_Logger(provider), _Email, new ContactParty("Jane", _Email));

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Signup ***** as ContactParty { Name = Jane, Email = ***** }");
        entry["Email"].Should().Be("*****");
        entry["Party"].Should().Be("ContactParty { Name = Jane, Email = ***** }");
    }

    [Fact]
    public void should_redact_a_classified_member_of_an_object_in_a_scope()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);

        // when
        using (logger.BeginScope("For {@Customer}", new Customer(_Email, "gold")))
        {
            logger.LogInformation("inside");
        }

        // then
        sink.Entries.SelectMany(e => e.Scopes)
            .Should()
            .Contain(new KeyValuePair<string, object?>("@Customer", "Customer { Email = *****, Tier = gold }"));
    }

    [Fact]
    public void should_leave_an_object_raw_when_no_redactor_provider_is_registered()
    {
        // given: logging without AddHeadlessRedaction keeps the provider's own rendering
        using var sink = new RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink));
        using var provider = services.BuildServiceProvider();
        var customer = new Customer(_Email, "gold");

        // when
        _Logger(provider).LogInformation("Saw {@Customer}", customer);

        // then
        sink.Entries.Should().ContainSingle().Which["@Customer"].Should().BeSameAs(customer);
    }

    [Fact]
    public void should_log_a_collection_type_that_enumerates_itself_without_overflowing_the_stack()
    {
        // given: a type whose element type is itself, plain and with a classified member
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var plain = new PlainNode([new PlainNode([])]);
        var classified = new ClassifiedNode(_Email, [new ClassifiedNode(_Email, [])]);

        // when
        _Logger(provider).LogInformation("Saw {@Node}", plain);
        _Logger(provider).LogInformation("Saw {@Node}", classified);
        _Logger(provider).LogInformation("Saw {Tokens}", (object)Array.Empty<Token>());
        _Logger(provider).LogInformation("Saw {@Holder}", new TokenHolder(Root: null));

        // then
        sink.Entries.Should().HaveCount(4);
        sink.Entries.Should().AllSatisfy(e => e.Message.Should().NotContain(_Email));
    }

    [Fact]
    public void should_redact_a_positional_record_parameter_classified_without_a_property_target()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {@P}", new Positional(_Email, "gold"));

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Saw Positional { Email = *****, Tier = gold }");
    }

    [Fact]
    public void should_redact_a_classified_public_field_of_a_record()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {@X}", new FieldHolder("gold") { Email = _Email });

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain(_Email);
        entry.Message.Should().Be("Saw FieldHolder { Tier = gold, Email = ***** }");
    }

    [Fact]
    public void should_log_a_parent_with_hundreds_of_children_pointing_back_once()
    {
        // given: every child points back to its parent, so the graph is a cycle with a wide fan-out
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var parent = new TreeNode { Email = _Email };

        for (var i = 0; i < 300; i++)
        {
            parent.Children.Add(new TreeNode { Email = _Email, Parent = parent });
        }

        // when
        _Logger(provider).LogInformation("Saw {@Tree}", parent);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain(_Email);
        entry
            .Message.Should()
            .StartWith("Saw TreeNode { Email = *****, Parent = , Children = TreeNode { Email = *****");
        entry.Message.Should().EndWith(", ... }");
    }

    [Fact]
    public void should_log_an_unclassified_cycle_with_hundreds_of_children_once()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var parent = new PlainTreeNode();

        for (var i = 0; i < 300; i++)
        {
            parent.Children.Add(new PlainTreeNode { Parent = parent });
        }

        // when
        _Logger(provider).LogInformation("Saw {Tree}", parent);

        // then
        sink.Entries.Should().ContainSingle();
    }

    [Fact]
    public void should_project_a_child_that_reaches_classified_data_only_through_its_parent()
    {
        // given: the kid holds no classified member of its own; printing it raw would print the family raw
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var family = new Family { Email = _Email };
        family.Kids.Add(new Kid { Owner = family });

        // when
        _Logger(provider).LogInformation("Saw {@Family}", family);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be($"Saw Family {{ Email = *****, Kids = Kid {{ Owner = {typeof(Family)} }} }}");
    }

    [Fact]
    public void should_not_print_a_classified_member_nested_below_the_depth_cap_raw()
    {
        // given: a classified member further down than the walk looks
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var chain = new Link(Next: null, Leaf: new Customer(_Email, "gold"));

        for (var i = 0; i < 10; i++)
        {
            chain = new Link(chain, Leaf: null);
        }

        // when
        _Logger(provider).LogInformation("Saw {@Chain}", chain);

        // then: the level the walk does not reach prints as its type name
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain(_Email).And.Contain(typeof(Link).ToString());
        entry["@Chain"].Should().BeOfType<string>().Which.Should().NotContain(_Email);
    }

    [Fact]
    public void should_print_a_one_shot_sequence_as_its_type_name_without_enumerating_it()
    {
        // given: a sequence that gives its elements once, so reading it would leave the provider nothing
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var customers = new CountingSequence<Customer>([new(_Email, "gold"), new("bob@example.test", "silver")]);

        // when
        _Logger(provider).LogInformation("Batch {Customers}", customers);

        // then
        customers.Enumerations.Should().Be(0);
        sink.Entries.Should().ContainSingle().Which.Message.Should().Be("Batch " + typeof(CountingSequence<Customer>));
    }

    [Fact]
    public void should_not_run_a_logged_lazy_query()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var evaluations = 0;
        Customer[] source = [new(_Email, "gold"), new("bob@example.test", "silver")];
        var customers = source.Select(customer =>
        {
            evaluations++;

            return customer;
        });

        // when
        _Logger(provider).LogInformation("Batch {Customers}", customers);

        // then
        evaluations.Should().Be(0);
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Batch " + customers.GetType());
        entry["Customers"].Should().Be(customers.GetType().ToString());
    }

    [Fact]
    public void should_not_enumerate_a_lazy_sequence_reached_through_an_object_graph()
    {
        // given: shaped like a DbContext whose DbSet property would run a query when enumerated
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var rows = new CountingSequence<Customer>([new(_Email, "gold")]);
        var store = new Store(rows);

        // when
        _Logger(provider).LogInformation("Saw {@Store}", store);

        // then
        rows.Enumerations.Should().Be(0);
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be($"Saw Store {{ Rows = {typeof(CountingSequence<Customer>)} }}");
    }

    [Fact]
    public void should_print_an_exception_argument_as_the_provider_would_without_walking_its_members()
    {
        // given: an exception whose members reach a sequence that throws when enumerated, as an EF Core
        // DbUpdateException reaches a DbSet whose entity the model excludes
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var error = new PayloadException(new Store(new ThrowingSequence()));

        // when
        _Logger(provider).LogError("Save failed.{NewLine}{Error}", Environment.NewLine, error);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Save failed." + Environment.NewLine + error);
        entry["Error"].Should().BeSameAs(error);
    }

    [Fact]
    public void should_print_a_placeholder_when_a_collection_enumerator_throws_without_failing_the_call()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {Batch}", new Batch(new ThrowingCollection()));

        // then
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be("Saw Batch { Rows = The enumerator threw an exception: InvalidOperationException }");
    }

    [Fact]
    public void should_print_a_placeholder_when_a_value_text_throws_inside_a_projection()
    {
        // given: a record with a classified member beside a value whose ToString throws
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {Profile}", new Profile(_Email, new Exploding()));

        // then: the whole value is withheld, and the entry is still logged
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be($"Saw {typeof(Profile)} (redaction failed: InvalidOperationException)");
    }

    [Fact]
    public void should_print_a_placeholder_when_a_classified_name_holds_a_collection_that_throws()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink, static setup =>
            setup.ClassifyProperty("Rows", HeadlessDataClassifications.Private)
        );

        // when
        _Logger(provider).LogInformation("Saw {Rows}", new ThrowingCollection());

        // then
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be($"Saw {typeof(ThrowingCollection)} (redaction failed: InvalidOperationException)");
    }

    [Fact]
    public void should_not_run_the_factory_of_a_lazy_value()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var created = 0;
        var next = new Lazy<Customer>(() =>
        {
            created++;

            return new Customer(_Email, "gold");
        });

        // when
        _Logger(provider).LogInformation("Saw {@Pending}", new Pending(next));

        // then
        created.Should().Be(0);
        sink.Entries.Should().ContainSingle().Which.Message.Should().Be($"Saw Pending {{ Next = {next.GetType()} }}");
    }

    [Fact]
    public void should_not_read_the_navigations_of_an_entity_that_loads_them_lazily()
    {
        // given: an entity shaped the way EF Core injects its lazy loader, whose navigation getter runs a query
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var order = new LazyOrder();

        // when
        _Logger(provider).LogInformation("Saw {@Order}", order);

        // then
        order.Loads.Should().Be(0);
        sink.Entries.Should().ContainSingle().Which.Message.Should().Be("Saw " + typeof(LazyOrder));
    }

    [Fact]
    public void should_run_each_getter_once_per_log_call()
    {
        // given: a classified member two levels down, below a getter each level re-checks
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var tracker = new Tracker();

        // when
        _Logger(provider).LogInformation("Saw {Outer}", new Outer(new Inner(tracker, _Email)));

        // then
        tracker.Reads.Should().Be(1);
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be($"Saw Outer {{ Inner = Inner {{ Tracker = {typeof(Tracker)}, Email = ***** }} }}");
    }

    [Fact]
    public void should_stop_reading_values_past_the_budget_of_one_log_call()
    {
        // given: 100 branches of 100 values each, none classified, each value read through a getter
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var tally = new Tally();
        List<object> branches = [];

        for (var i = 0; i < 100; i++)
        {
            List<object> leaves = [];

            for (var j = 0; j < 100; j++)
            {
                leaves.Add(new Counted(tally));
            }

            branches.Add(new Branch(leaves));
        }

        // when
        _Logger(provider).LogInformation("Saw {Tree}", new Branch(branches));

        // then: the walk gave up well before reading every value, and the unread part prints as type names
        tally.Reads.Should().BeLessThan(5_000);
        sink.Entries.Should().ContainSingle().Which.Message.Should().Contain(typeof(List<object>).ToString());
    }

    [Fact]
    public void should_cut_the_text_of_one_projection_at_the_budget()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var body = new string('x', 40_000);

        // when
        _Logger(provider).LogInformation("Saw {Note}", new Note(_Email, body));

        // then
        var text = sink.Entries.Should().ContainSingle().Subject["Note"].Should().BeOfType<string>().Subject;
        text.Should().HaveLength((32 * 1024) + "...".Length);
        text.Should().StartWith("Note { Email = *****, Body = xxx").And.EndWith("x...");
    }

    [Fact]
    public void should_let_an_out_of_memory_failure_through()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);

        // when
        var log = () => logger.LogInformation("Saw {Batch}", new Batch(new StarvedCollection()));

        // then
        log.Should().Throw<OutOfMemoryException>();
    }

    [Fact]
    public void should_pass_a_collection_of_unclassified_values_through_as_the_same_instance()
    {
        // given: a collection can be read again, so the provider keeps the original value
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        List<object> values = [42, "gold"];

        // when
        _Logger(provider).LogInformation("Batch {Values}", values);

        // then
        sink.Entries.Should().ContainSingle().Which["Values"].Should().BeSameAs(values);
    }

    [Fact]
    public void should_read_a_collection_once_for_both_detection_and_projection()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var projection = new ClassifiedObjectProjection(provider.GetRequiredService<IRedactorProvider>());
        var customers = new CountingCollection<Customer>([new(_Email, "gold"), new("bob@example.test", "silver")]);

        // when
        var projected = projection.TryProject(customers, captured: false, out var text);

        // then
        projected.Should().BeTrue();
        text.Should().Be("Customer { Email = *****, Tier = gold }, Customer { Email = *****, Tier = silver }");
        customers.Enumerations.Should().Be(1);
    }

    [Fact]
    public void should_pass_a_sequence_of_safe_elements_through_as_the_same_instance()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        List<Order> orders = [new(1, "open"), new(2, "closed")];

        // when
        _Logger(provider).LogInformation("Placed {Orders}", orders);

        // then
        sink.Entries.Should().ContainSingle().Which["Orders"].Should().BeSameAs(orders);
    }

    [Theory]
    [InlineData("type")]
    [InlineData("method")]
    [InlineData("property")]
    [InlineData("parameter")]
    [InlineData("assembly")]
    [InlineData("module")]
    [InlineData("uri")]
    [InlineData("version")]
    [InlineData("culture")]
    [InlineData("ip-address")]
    [InlineData("ip-endpoint")]
    [InlineData("time-zone")]
    [InlineData("encoding")]
    [InlineData("http-method")]
    [InlineData("string-builder")]
    [InlineData("cancellation-token")]
    [InlineData("exception")]
    [InlineData("file-info")]
    [InlineData("regex")]
    [InlineData("regex-match")]
    [InlineData("big-integer")]
    public void should_print_a_logged_bcl_value_as_the_provider_would(string kind)
    {
        // given
        object value = kind switch
        {
            "type" => typeof(Order),
            "method" => typeof(Order).GetMethod(nameof(Order.ToString), _DeclaredPublic, Type.EmptyTypes)!,
            "property" => typeof(Order).GetProperty(nameof(Order.Id), _DeclaredPublic)!,
            "parameter" => typeof(Order).GetConstructors()[0].GetParameters()[0],
            "assembly" => typeof(Order).Assembly,
            "module" => typeof(Order).Module,
            "uri" => new Uri("https://example.test/orders"),
            "version" => new Version(1, 2, 3),
            "culture" => CultureInfo.InvariantCulture,
            "ip-address" => IPAddress.Loopback,
            "ip-endpoint" => new IPEndPoint(IPAddress.Loopback, 8080),
            "time-zone" => TimeZoneInfo.Utc,
            "encoding" => Encoding.UTF8,
            "http-method" => HttpMethod.Get,
            "string-builder" => new StringBuilder("built"),
            "cancellation-token" => CancellationToken.None,
            "exception" => new InvalidOperationException("boom"),
            "file-info" => new FileInfo("orders.csv"),
            "regex" => new Regex("^a+$", RegexOptions.None, TimeSpan.FromSeconds(1)),
            "regex-match" => Regex.Match("aab", "a+", RegexOptions.None, TimeSpan.FromSeconds(1)),
            "big-integer" => new BigInteger(42),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, message: null),
        };

        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider).LogInformation("Saw {Value}", value);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Saw " + value, kind);
        entry["Value"].Should().Be(value, kind);
    }

    [Fact]
    public void should_pass_an_http_message_through_as_the_same_instance()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.test/orders");
        request.Headers.Add("X-Region", "eu");
        request.Content = new StringContent("{}");
        using var response = new HttpResponseMessage(HttpStatusCode.Accepted);
        response.RequestMessage = request;
        response.Headers.Add("X-Region", "eu");

        // when
        logger.LogInformation("Sent {Request}", request);
        logger.LogInformation("Received {Response}", response);
        logger.LogInformation("Headers {Headers}", request.Headers);

        // then
        sink.Entries.Should().HaveCount(3);
        sink.Entries[0]["Request"].Should().BeSameAs(request);
        sink.Entries[1]["Response"].Should().BeSameAs(response);
        sink.Entries[2]["Headers"].Should().BeSameAs(request.Headers);
    }

    [Fact]
    public void should_pass_a_json_node_through_as_the_same_instance()
    {
        // given: a node inside a document reaches the whole document through its parent
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var document = JsonNode.Parse("""{"codes":[1,2],"buyer":{"id":7}}""")!;
        var codes = document["codes"]!;
        var buyer = document["buyer"]!;

        // when
        logger.LogInformation("Codes {Codes}", codes);
        logger.LogInformation("Buyer {Buyer}", buyer);
        logger.LogInformation("Id {Id}", buyer["id"]);
        logger.LogInformation("Document {Document}", document);

        // then
        sink.Entries.Should().HaveCount(4);
        sink.Entries[0]["Codes"].Should().BeSameAs(codes);
        sink.Entries[0].Message.Should().Be("Codes 1, 2");
        sink.Entries[1]["Buyer"].Should().BeSameAs(buyer);
        sink.Entries[2]["Id"].Should().BeSameAs(buyer["id"]);
        sink.Entries[2].Message.Should().Be("Id 7");
        sink.Entries[3]["Document"].Should().BeSameAs(document);
    }

    [Fact]
    public void should_print_the_members_of_a_captured_class_without_classified_members()
    {
        // given: a class whose ToString prints only its name, holding another such class
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var shipment = new Shipment
        {
            Id = 7,
            Carrier = new Carrier { Name = "acme" },
        };

        // when
        _Logger(provider).LogInformation("Sent {@Shipment}", shipment);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Sent Shipment { Id = 7, Carrier = Carrier { Name = acme } }");
        entry["@Shipment"].Should().Be("Shipment { Id = 7, Carrier = Carrier { Name = acme } }");
    }

    [Fact]
    public void should_pass_a_class_without_classified_members_through_when_not_captured()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var shipment = new Shipment
        {
            Id = 7,
            Carrier = new Carrier { Name = "acme" },
        };

        // when
        _Logger(provider).LogInformation("Sent {Shipment}", shipment);

        // then: without the capture prefix the provider prints the object as it would without redaction
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry["Shipment"].Should().BeSameAs(shipment);
        entry.Message.Should().Be("Sent " + typeof(Shipment));
    }

    [Fact]
    public void should_keep_a_captured_type_that_writes_its_own_text()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var money = new Money(10, "USD");

        // when
        _Logger(provider).LogInformation("Paid {@Amount}", money);

        // then: a type's own ToString is its chosen text, so it is not replaced by its members
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry["@Amount"].Should().BeSameAs(money);
        entry.Message.Should().Be("Paid 10 USD");
    }

    [Fact]
    public void should_redact_each_element_of_a_classified_collection_member()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);

        // when
        _Logger(provider)
            .LogInformation("Saw {@Value}", new Mailing(["a@example.test", null, "b@example.test"], "weekly"));

        // then: each element is one redacted value, and a null element stays visible as null
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be("Saw Mailing { Recipients = [*****, (null), *****], Cadence = weekly }");
    }

    [Fact]
    public void should_print_a_null_element_beside_a_projected_one_in_a_logged_list()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        List<Customer?> customers = [new(_Email, "gold"), null];

        // when
        _Logger(provider).LogInformation("Batch {Customers}", customers);

        // then
        sink.Entries.Should()
            .ContainSingle()
            .Which.Message.Should()
            .Be("Batch Customer { Email = *****, Tier = gold }, (null)");
    }

    [Fact]
    public void should_project_both_objects_when_a_member_getter_logs_while_its_owner_is_projected()
    {
        // given: reading Note logs another classified object through the same logger
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);

        // when
        logger.LogInformation("Saw {@Value}", new Chatty(logger));

        // then: the inner entry has its own walk and leaves the outer text intact
        sink.Entries.Select(e => e.Message)
            .Should()
            .Equal("Inner Customer { Email = *****, Tier = silver }", "Saw Chatty { Email = *****, Note = noted }");
    }

    [Fact]
    public void should_redact_classified_members_of_a_record_that_also_implements_enumerable()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var scopes = new ScopeCapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink).AddProvider(scopes));
        services.AddHeadlessRedaction(static setup =>
            setup.ConfigureRedaction(static redaction =>
                redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
            )
        );
        using var provider = services.BuildServiceProvider();
        var logger = _Logger(provider);
        var batch = new ClassifiedBatch(_Email, ["a", "b"]);
        var nested = new NestedCustomerBatch(new Customer(_Email, "gold"), ["a"]);

        // when
        logger.LogInformation("Batch {@Batch}", batch);
        logger.LogInformation("Batch {Batch}", batch);
        using (logger.BeginScope(batch))
        {
            logger.LogInformation("Scoped");
        }

        logger.LogInformation("Nested {Batch}", nested);

        // then
        sink.Entries.Should().HaveCount(4);
        sink.Entries.Should().AllSatisfy(e => e.Message.Should().NotContain(_Email));
        sink.Entries[0]["@Batch"]
            .Should()
            .BeOfType<string>()
            .Which.Should()
            .StartWith("ClassifiedBatch { Email = *****");
        sink.Entries[1]["Batch"]
            .Should()
            .BeOfType<string>()
            .Which.Should()
            .StartWith("ClassifiedBatch { Email = *****");
        scopes
            .Scopes.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<string>()
            .Which.Should()
            .StartWith("ClassifiedBatch { Email = *****");
        sink.Entries[3]
            .Message.Should()
            .StartWith("Nested NestedCustomerBatch { Owner = Customer { Email = *****, Tier = gold }");
    }

    [Fact]
    public void should_redact_a_sequence_implementing_multiple_enumerable_interfaces_when_one_element_type_is_classified()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var sequence = new DualSequence([new Customer(_Email, "gold")]);

        // when
        _Logger(provider).LogInformation("Items {Items}", sequence);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().NotContain(_Email);
        entry.Message.Should().Be("Items Customer { Email = *****, Tier = gold }");
    }

    [Fact]
    public void should_redact_a_classified_collection_subclass_in_an_interface_or_unsealed_slot()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var defineInterface = LoggerMessage.Define<IReadOnlyList<string>>(
            LogLevel.Information,
            new EventId(101),
            "Tokens {Tokens}"
        );
        var defineList = LoggerMessage.Define<List<string>>(LogLevel.Information, new EventId(102), "Tokens {Tokens}");
        var classified = new PrivateTokens { _Email };
        var plain = new List<string> { "open", "closed" };
        var plainRecord = new AuditRecord(plain);

        // when
        defineInterface(logger, classified, null);
        defineList(logger, classified, null);
        logger.LogInformation("Audit {@Record}", new AuditRecord(classified));
        defineInterface(logger, plain, null);
        logger.LogInformation("Audit {@Record}", plainRecord);

        // then
        sink.Entries.Should().HaveCount(5);
        sink.Entries[0].Message.Should().Be("Tokens *****");
        sink.Entries[1].Message.Should().Be("Tokens *****");
        sink.Entries[2].Message.Should().Be("Audit AuditRecord { Values = ***** }");
        sink.Entries[3].Message.Should().Be("Tokens open, closed");
        sink.Entries[3]["Tokens"].Should().BeSameAs(plain);
        sink.Entries[4]["@Record"].Should().BeSameAs(plainRecord);
    }

    [Fact]
    public void should_redact_a_record_that_hides_a_classified_base_member_with_new()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var derived = new HidingCustomer(_Email, "derived@example.test", "pro");
        var derivedParam = new HidingParamCustomer(_Email, "derived@example.test");
        var derivedNested = new HidingNestedRecord(new Customer(_Email, "gold"), "public");
        var plain = new HidingPlainRecord("base", "derived");

        // when
        logger.LogInformation("Saw {Customer}", derived);
        logger.LogInformation("Saw {@Customer}", derived);
        logger.LogInformation("Saw {Customer}", derivedParam);
        logger.LogInformation("Saw {Holder}", derivedNested);
        logger.LogInformation("Saw {Plain}", plain);

        // then
        sink.Entries.Should().HaveCount(5);
        sink.Entries[0].Message.Should().Be("Saw HidingCustomer { Plan = pro, Email = ***** }");
        sink.Entries[1].Message.Should().Be("Saw HidingCustomer { Plan = pro, Email = ***** }");
        sink.Entries[2].Message.Should().Be("Saw HidingParamCustomer { Email = ***** }");
        sink.Entries[3].Message.Should().Be("Saw HidingNestedRecord { Payload = public }");
        sink.Entries[4]["Plain"].Should().BeSameAs(plain);
    }

    [Fact]
    public void should_project_a_record_struct_logged_without_the_capture_prefix()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);

        // when
        logger.LogInformation("Saw {Customer}", new CustomerStruct(_Email, "gold"));
        logger.LogInformation("Saw {Customer}", new MutableCustomerStruct(_Email, "silver"));
        logger.LogInformation("Saw {Customer}", new CustomToStringRecordStruct(_Email, "gold"));
        logger.LogInformation("Saw {Customer}", new PlainClassifiedStruct { Email = _Email });

        // then
        sink.Entries.Should().HaveCount(4);
        sink.Entries[0].Message.Should().Be("Saw CustomerStruct { Email = *****, Tier = gold }");
        sink.Entries[0]["Customer"].Should().Be("CustomerStruct { Email = *****, Tier = gold }");
        sink.Entries[1].Message.Should().Be("Saw MutableCustomerStruct { Email = *****, Tier = silver }");
        sink.Entries[2].Message.Should().Be("Saw " + typeof(CustomToStringRecordStruct));
        sink.Entries[3].Message.Should().Be("Saw " + typeof(PlainClassifiedStruct));
    }

    [Fact]
    public void should_not_enumerate_a_queryable_or_lazy_sequence_under_a_classified_property_name()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink, static setup =>
            setup.ClassifyProperty("Rows", HeadlessDataClassifications.Private)
        );
        var logger = _Logger(provider);
        var evaluations = 0;
        var lazy = new[] { _Email, "bob@example.test" }.Select(value =>
        {
            evaluations++;

            return value;
        });
        var queryable = new[] { _Email }.AsQueryable();
        var custom = new SecretToStringSequence([_Email]);

        // when
        logger.LogInformation("Lazy {Rows}", lazy);
        logger.LogInformation("Queryable {Rows}", queryable);
        logger.LogInformation("Custom {Rows}", custom);
        logger.LogInformation("Member {@Holder}", new ClassifiedSequenceMember(custom));

        // then
        evaluations.Should().Be(0);
        custom.Enumerations.Should().Be(0);
        custom.ToStringCalls.Should().Be(0);
        sink.Entries.Should().HaveCount(4);
        sink.Entries[0]["Rows"].Should().Be(lazy.GetType().ToString());
        sink.Entries[1]["Rows"].Should().Be(queryable.GetType().ToString());
        sink.Entries[2]["Rows"].Should().Be(typeof(SecretToStringSequence).ToString());
        sink.Entries[3]
            .Message.Should()
            .Be($"Member ClassifiedSequenceMember {{ Rows = {typeof(SecretToStringSequence)} }}");
    }

    [Fact]
    public void should_cap_a_materialized_collection_under_a_classified_property_name()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink, static setup =>
            setup.ClassifyProperty("Rows", HeadlessDataClassifications.Private)
        );
        var logger = _Logger(provider);
        List<string> large = [.. Enumerable.Range(0, 150).Select(static i => $"user-{i}@example.test")];
        List<string> exact = [.. Enumerable.Range(0, 100).Select(static i => $"user-{i}@example.test")];

        // when
        logger.LogInformation("Large {Rows}", large);
        logger.LogInformation("Exact {Rows}", exact);

        // then
        sink.Entries.Should().HaveCount(2);
        var largeValues = sink.Entries[0]["Rows"].Should().BeOfType<string[]>().Subject;
        largeValues.Should().HaveCount(101);
        largeValues[..100].Should().AllBe("*****");
        largeValues[100].Should().Be("...");

        var exactValues = sink.Entries[1]["Rows"].Should().BeOfType<string[]>().Subject;
        exactValues.Should().HaveCount(100);
        exactValues.Should().AllBe("*****");
    }

    [Fact]
    public void should_project_a_sequence_class_with_an_unsafe_member_while_printing_its_elements()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var scopes = new ScopeCapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink).AddProvider(scopes));
        services.AddHeadlessRedaction(static setup =>
            setup.ConfigureRedaction(static redaction =>
                redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
            )
        );
        using var provider = services.BuildServiceProvider();
        var logger = _Logger(provider);
        var customer = new Customer(_Email, "gold");
        var batch = new CustomerBatch(customer, ["a", "b"]);
        var emptyObjects = new EmptyObjectBatch(customer);
        var hidingSequence = new HidingSequence(customer, "public", ["a", "b"]);
        var lazyBatch = new LazyCustomerBatch(customer, ["a", "b"]);
        var orderList = new OrderList(new PlainHarmlessMeta()) { new(1, "open") };
        var classifiedOrderList = new OrderList(new ClassifiedHarmlessMeta(_Email)) { new(1, "open") };
        var orderSet = new HashSet<Order> { new(1, "open") };
        var counts = new Dictionary<string, int>(StringComparer.Ordinal) { ["a"] = 1 };
        var defineBatch = LoggerMessage.Define<CustomerBatch>(
            LogLevel.Information,
            new EventId(104),
            "Defined {Batch}"
        );

        // when
        logger.LogInformation("Batch {Batch}", batch);
        logger.LogInformation("Batch {@Batch}", batch);
        defineBatch(logger, batch, null);
        using (logger.BeginScope("For {Batch}", batch))
        {
            logger.LogInformation("ScopedValue");
        }

        using (logger.BeginScope(batch))
        {
            logger.LogInformation("ScopedSelf");
        }

        logger.LogInformation("Empty {Batch}", emptyObjects);
        logger.LogInformation("Empty {@Batch}", emptyObjects);
        using (logger.BeginScope(emptyObjects))
        {
            logger.LogInformation("ScopedEmpty");
        }

        logger.LogInformation("Hidden {Batch}", hidingSequence);
        logger.LogInformation("Lazy {Batch}", lazyBatch);
        logger.LogInformation("Orders {Orders}", orderList);
        logger.LogInformation("ClassifiedOrders {Orders}", classifiedOrderList);
        logger.LogInformation("Set {Orders}", orderSet);
        logger.LogInformation("Counts {Counts}", counts);

        // then
        sink.Entries.Should().HaveCount(14);
        sink.Entries[0]["Batch"].Should().Be("a, b");
        sink.Entries[0].Message.Should().Be("Batch a, b");
        sink.Entries[1]["@Batch"].Should().Be("a, b");
        sink.Entries[1].Message.Should().Be("Batch a, b");
        sink.Entries[2]["Batch"].Should().Be("a, b");
        sink.Entries[2].Message.Should().Be("Defined a, b");
        sink.Entries[3].Scopes.Should().Contain(new KeyValuePair<string, object?>("Batch", "a, b"));
        sink.Entries[5]["Batch"].Should().Be("");
        sink.Entries[6]["@Batch"].Should().Be("");
        sink.Entries[8]["Batch"].Should().Be("a, b");
        sink.Entries[8].Message.Should().Be("Hidden a, b");
        lazyBatch.Enumerations.Should().Be(0);
        sink.Entries[9]["Batch"].Should().Be(typeof(LazyCustomerBatch).ToString());
        sink.Entries[10]["Orders"].Should().BeSameAs(orderList);
        sink.Entries[10].Message.Should().Be("Orders Order { Id = 1, State = open }");
        sink.Entries[11]["Orders"].Should().Be("Order { Id = 1, State = open }");
        sink.Entries[12]["Orders"].Should().BeSameAs(orderSet);
        sink.Entries[12].Message.Should().Be("Set Order { Id = 1, State = open }");
        sink.Entries[13]["Counts"].Should().BeSameAs(counts);
        sink.Entries[13].Message.Should().Be("Counts [a, 1]");
        scopes.Scopes.Should().ContainInOrder("a, b", "");
        scopes.Scopes.Should().NotContain(s => ReferenceEquals(s, batch) || ReferenceEquals(s, emptyObjects));
    }

    [Fact]
    public void should_pass_values_with_harmless_members_of_open_types_through_as_the_same_instance()
    {
        // given: an interface or object member is checked by the value it holds, not by its declared type
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var summary = new OrderSummary(new PlainHarmlessMeta()) { new(1, "open") };
        var hiding = new HidingObjectRecord("base", "derived");
        var spans = new SpanHolder("abc");

        // when
        logger.LogInformation("Orders {Orders}", summary);
        logger.LogInformation("Saw {Record}", hiding);
        logger.LogInformation("Saw {Text}", spans);

        // then
        sink.Entries.Should().HaveCount(3);
        sink.Entries[0]["Orders"].Should().BeSameAs(summary);
        sink.Entries[1]["Record"].Should().BeSameAs(hiding);
        sink.Entries[1].Message.Should().Be("Saw HidingObjectRecord { Payload = base, Payload = derived }");
        sink.Entries[2]["Text"].Should().BeSameAs(spans);
        sink.Entries[2].Message.Should().Be("Saw abc");
    }

    [Fact]
    public void should_check_the_members_of_a_lazy_sequence_without_enumerating_it()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var projection = new ClassifiedObjectProjection(provider.GetRequiredService<IRedactorProvider>());
        var harmless = new LazyTaggedSequence(new PlainHarmlessMeta(), ["a", "b"]);
        var classified = new LazyTaggedSequence(new ClassifiedHarmlessMeta(_Email), ["a", "b"]);

        // when
        var harmlessProjected = projection.TryProject(harmless, captured: false, out _);
        var classifiedProjected = projection.TryProject(classified, captured: false, out var text);

        // then
        harmlessProjected.Should().BeFalse();
        classifiedProjected.Should().BeTrue();
        text.Should().Be(typeof(LazyTaggedSequence).ToString());
        harmless.Enumerations.Should().Be(0);
        classified.Enumerations.Should().Be(0);
    }

    [Fact]
    public void should_apply_data_classifications_declared_on_interfaces()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var explicitEmail = new ExplicitInterfaceEmail(_Email);
        var defaultEmail = new DefaultInterfaceEmail();

        // when
        logger.LogInformation("Saw {Value}", new InterfaceClassifiedValue(_Email));
        logger.LogInformation("Saw {Value}", new DerivedInterfaceClassifiedValue(_Email));
        logger.LogInformation("Saw {Customer}", new InterfaceEmailRecord(_Email, "gold"));
        logger.LogInformation("Saw {@Customer}", new InterfaceEmailRecord(_Email, "gold"));
        logger.LogInformation("Saw {Customer}", explicitEmail);
        logger.LogInformation("Saw {@Customer}", explicitEmail);
        logger.LogInformation("Saw {Customer}", defaultEmail);
        logger.LogInformation("Saw {@Customer}", defaultEmail);

        // then
        sink.Entries.Should().HaveCount(8);
        sink.Entries.Should().AllSatisfy(e => e.Message.Should().NotContain(_Email));
        sink.Entries[0].Message.Should().Be("Saw *****");
        sink.Entries[0]["Value"].Should().Be("*****");
        sink.Entries[1].Message.Should().Be("Saw *****");
        sink.Entries[2].Message.Should().Be("Saw InterfaceEmailRecord { Email = *****, Tier = gold }");
        sink.Entries[3].Message.Should().Be("Saw InterfaceEmailRecord { Email = *****, Tier = gold }");
        sink.Entries[4].Message.Should().Be("Saw " + typeof(ExplicitInterfaceEmail));
        sink.Entries[5].Message.Should().Be("Saw ExplicitInterfaceEmail { Tier = gold }");
        sink.Entries[6].Message.Should().Be("Saw " + typeof(DefaultInterfaceEmail));
        sink.Entries[7].Message.Should().Be("Saw DefaultInterfaceEmail { Tier = gold }");
        explicitEmail.ToStringCalls.Should().Be(0);
        defaultEmail.ToStringCalls.Should().Be(0);
    }

    [Fact]
    public void should_project_types_with_classified_members_that_cannot_be_shown()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var indexer = new DerivedFromClassifiedIndexer(_Email);
        var privateProperty = new DerivedWithPrivateProperty(_Email);
        var privateField = new DerivedWithPrivateField(_Email);
        var explicitMember = new ClassifiedExplicitImplementation(_Email);

        // when
        logger.LogInformation("Saw {Value}", indexer);
        logger.LogInformation("Saw {@Value}", indexer);
        logger.LogInformation("Saw {Value}", privateProperty);
        logger.LogInformation("Saw {@Value}", privateProperty);
        logger.LogInformation("Saw {Value}", privateField);
        logger.LogInformation("Saw {@Value}", privateField);
        logger.LogInformation("Saw {Value}", explicitMember);
        logger.LogInformation("Saw {@Value}", explicitMember);

        // then
        sink.Entries.Should().HaveCount(8);
        sink.Entries.Should().AllSatisfy(e => e.Message.Should().NotContain(_Email));
        sink.Entries[0].Message.Should().Be("Saw " + typeof(DerivedFromClassifiedIndexer));
        sink.Entries[1].Message.Should().Be("Saw DerivedFromClassifiedIndexer { Tier = gold }");
        sink.Entries[2].Message.Should().Be("Saw " + typeof(DerivedWithPrivateProperty));
        sink.Entries[3].Message.Should().Be("Saw DerivedWithPrivateProperty { Tier = gold }");
        sink.Entries[4].Message.Should().Be("Saw " + typeof(DerivedWithPrivateField));
        sink.Entries[5].Message.Should().Be("Saw DerivedWithPrivateField { Tier = gold }");
        sink.Entries[6].Message.Should().Be("Saw " + typeof(ClassifiedExplicitImplementation));
        sink.Entries[7].Message.Should().Be("Saw ClassifiedExplicitImplementation { Tier = gold }");
        indexer.ToStringCalls.Should().Be(0);
        privateProperty.ToStringCalls.Should().Be(0);
        privateField.ToStringCalls.Should().Be(0);
        explicitMember.ToStringCalls.Should().Be(0);
    }

    [Fact]
    public void should_treat_memory_types_as_opaque_when_their_element_type_is_not_statically_safe()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var defineReadOnly = LoggerMessage.Define<ReadOnlyMemory<Customer>>(
            LogLevel.Information,
            new EventId(103),
            "Items {Items}"
        );
        ReadOnlyMemory<Customer> customers = new[] { new Customer(_Email, "gold") };
        Memory<Customer> mutableCustomers = new[] { new Customer(_Email, "gold") };
        ReadOnlyMemory<object> objects = new object[] { new Customer(_Email, "gold") };
        ReadOnlyMemory<Order> orders = new[] { new Order(1, "open") };
        Memory<int> numbers = new[] { 1, 2 };
        var text = "hello".AsMemory();

        // when
        logger.LogInformation("Items {Items}", customers);
        logger.LogInformation("Items {Items}", mutableCustomers);
        logger.LogInformation("Items {Items}", objects);
        defineReadOnly(logger, customers, null);
        logger.LogInformation("Holder {@Holder}", new MemoryHolder(customers));
        logger.LogInformation("Items {Items}", orders);
        logger.LogInformation("Items {Items}", numbers);
        logger.LogInformation("Items {Items}", text);

        // then
        sink.Entries.Should().HaveCount(8);
        sink.Entries[0]["Items"].Should().Be(typeof(ReadOnlyMemory<Customer>).ToString());
        sink.Entries[1]["Items"].Should().Be(typeof(Memory<Customer>).ToString());
        sink.Entries[2]["Items"].Should().Be(typeof(ReadOnlyMemory<object>).ToString());
        sink.Entries[3]["Items"].Should().Be(typeof(ReadOnlyMemory<Customer>).ToString());
        sink.Entries[4].Message.Should().Be($"Holder MemoryHolder {{ Items = {typeof(ReadOnlyMemory<Customer>)} }}");
        sink.Entries[5]["Items"].Should().Be(orders);
        sink.Entries[6]["Items"].Should().Be(numbers);
        sink.Entries[7]["Items"].Should().Be(text);
        sink.Entries[7].Message.Should().Be("Items hello");
    }

    [Fact]
    public void should_project_an_object_when_an_unsafe_getter_throws()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var holder = new ThrowingNestedHolder(new Customer(_Email, "gold"));

        // when
        logger.LogInformation("Saw {Holder}", holder);
        logger.LogInformation("Saw {@Holder}", holder);

        // then
        sink.Entries.Should().HaveCount(2);
        holder.ToStringCalls.Should().Be(0);
        sink.Entries[0]["Holder"].Should().Be(typeof(ThrowingNestedHolder).ToString());
        sink.Entries[0].Message.Should().Be("Saw " + typeof(ThrowingNestedHolder));
        sink.Entries[1]["@Holder"]
            .Should()
            .Be(
                "ThrowingNestedHolder { Owner = The property accessor threw an exception: InvalidOperationException, Tier = gold }"
            );
    }

    [Fact]
    public void should_not_enumerate_a_leaf_collection_under_a_classified_name_or_member()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink, static setup =>
            setup.ClassifyProperty("Rows", HeadlessDataClassifications.Private)
        );
        var logger = _Logger(provider);
        var bag = new PersistentBag([_Email, "bob@example.test"]);

        // when
        logger.LogInformation("Saw {Rows}", bag);
        logger.LogInformation("Member {@Holder}", new ClassifiedSequenceMember(bag));

        // then
        bag.Enumerations.Should().Be(0);
        sink.Entries.Should().HaveCount(2);
        sink.Entries[0]["Rows"].Should().Be(typeof(PersistentBag).ToString());
        sink.Entries[1].Message.Should().Be($"Member ClassifiedSequenceMember {{ Rows = {typeof(PersistentBag)} }}");
    }

    [Fact]
    public void should_not_run_the_factory_of_a_lazy_subclass()
    {
        // given
        using var sink = new RecordingLoggerProvider();
        using var provider = _Build(sink);
        var logger = _Logger(provider);
        var created = 0;
        var genericSub = new CustomLazy<Customer>(() =>
        {
            created++;

            return new Customer(_Email, "gold");
        });
        var concreteSub = new CustomerLazy(() =>
        {
            created++;

            return new Customer(_Email, "silver");
        });

        // when
        logger.LogInformation("Saw {@Pending}", new Pending(genericSub));
        logger.LogInformation("Saw {@Lazy}", concreteSub);

        // then
        created.Should().Be(0);
        sink.Entries.Should().HaveCount(2);
        sink.Entries[0].Message.Should().Be($"Saw Pending {{ Next = {typeof(CustomLazy<Customer>)} }}");
        sink.Entries[1].Message.Should().Be("Saw " + typeof(CustomerLazy));
    }

    // The generator rejects a parameter whose declared type has a classified member (LOGGEN035), so the case that
    // reaches run time is a derived value passed through an unclassified base type.
    [LoggerMessage(1, LogLevel.Information, "Signup {Email} as {Party}")]
    private static partial void LogSignup(ILogger logger, [PrivateData] string email, Party party);

    private static ILogger _Logger(IServiceProvider provider) =>
        provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

    private static ServiceProvider _Build(
        RecordingLoggerProvider sink,
        Action<HeadlessRedactionSetupBuilder>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink));
        services.AddHeadlessRedaction(setup =>
        {
            setup.ConfigureRedaction(static redaction =>
                redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
            );
            configure?.Invoke(setup);
        });

        return services.BuildServiceProvider();
    }

    public sealed record Customer([property: PrivateData] string Email, string Tier);

    public sealed record Order(int Id, string State);

    public record Envelope(string Id, Customer Payload);

    public sealed record Box(object Value);

    public sealed class Shipment
    {
        public int Id { get; init; }

        public Carrier? Carrier { get; init; }
    }

    public sealed class Carrier
    {
        public string Name { get; init; } = "";
    }

    public sealed class Money(decimal amount, string currency)
    {
        public decimal Amount => amount;

        public string Currency => currency;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{amount} {currency}");
    }

    public sealed record Mailing([property: PrivateData] List<string?> Recipients, string Cadence);

    public sealed class Chatty(ILogger logger)
    {
        [PrivateData]
        public string Email => _Email;

        public string Note
        {
            get
            {
                logger.LogInformation("Inner {@Customer}", new Customer(_Email, "silver"));

                return "noted";
            }
        }
    }

    public abstract record Party(string Name);

    public sealed record ContactParty(string Name, [property: PrivateData] string Email) : Party(Name);

    [PrivateData]
    public sealed class MailAddress(string value)
    {
        public override string ToString() => value;
    }

    public sealed class Contact
    {
        [PrivateData]
        public required string Email { get; init; }

        public override string ToString() => "Contact " + Email;
    }

    public sealed class ThrowingHolder
    {
        [PrivateData]
        public required string Email { get; init; }

        public string Broken => throw new InvalidOperationException("boom");
    }

    public sealed record Profile([property: PrivateData] string Email, Exploding Badge);

    public sealed class Exploding
    {
#pragma warning disable CA1065 // The fixture is a broken type on purpose: the test proves its throwing ToString cannot fail a log call.
        public override string ToString() => throw new InvalidOperationException("The badge cannot be printed.");
#pragma warning restore CA1065
    }

    public sealed record Pending(Lazy<Customer> Next);

    // Shaped like an EF Core entity that takes the lazy-loading delegate through its constructor.
    public sealed class LazyOrder
    {
#pragma warning disable CA1823 // Never called: it marks the entity the way EF Core's constructor injection does.
        private readonly Action<object, string> _lazyLoader = static (_, _) => { };
#pragma warning restore CA1823

        public int Loads { get; private set; }

        public Customer Customer
        {
            get
            {
                Loads++;

                return new Customer(_Email, "gold");
            }
        }
    }

    public sealed record Outer(Inner Inner);

    public sealed record Inner(Tracker Tracker, [property: PrivateData] string Email);

    public sealed class Tracker
    {
        public int Reads { get; private set; }

        public object Value
        {
            get
            {
                Reads++;

                return "tracked";
            }
        }
    }

    public sealed record Branch(List<object> Children);

    public sealed class Tally
    {
        public int Reads { get; set; }
    }

    public sealed class Counted(Tally tally)
    {
        public object Value
        {
            get
            {
                tally.Reads++;

                return "leaf";
            }
        }
    }

    public sealed record Note([property: PrivateData] string Email, string Body);

    public sealed class StarvedCollection : IReadOnlyCollection<object>
    {
        public int Count => 1;

#pragma warning disable MA0012 // The test proves an out-of-memory failure is never swallowed, so it must raise one.
        public IEnumerator<object> GetEnumerator() => throw new OutOfMemoryException();
#pragma warning restore MA0012

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed record Store(IEnumerable<Customer> Rows);

    public sealed record Batch(IReadOnlyCollection<object> Rows);

    public sealed class PayloadException(Store payload) : InvalidOperationException("The save failed.")
    {
        public Store Payload { get; } = payload;
    }

    // A sequence that computes its elements on enumeration, the way a query does, and counts how often it ran.
    public sealed class CountingSequence<T>(IEnumerable<T> source) : IEnumerable<T>
    {
        public int Enumerations { get; private set; }

        public IEnumerator<T> GetEnumerator()
        {
            Enumerations++;

            return source.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class CountingCollection<T>(IReadOnlyCollection<T> source) : IReadOnlyCollection<T>
    {
        public int Enumerations { get; private set; }

        public int Count => source.Count;

        public IEnumerator<T> GetEnumerator()
        {
            Enumerations++;

            return source.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Throws the way an EF Core DbSet does for an entity type the model excludes.
    public sealed class ThrowingSequence : IEnumerable<Customer>
    {
        public IEnumerator<Customer> GetEnumerator() =>
            throw new InvalidOperationException("Cannot create a DbSet for 'Customer'.");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class ThrowingCollection : IReadOnlyCollection<object>
    {
        public int Count => 1;

        public IEnumerator<object> GetEnumerator() =>
            throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record Positional([PrivateData] string Email, string Tier);

    private sealed record FieldHolder(string Tier)
    {
        [PrivateData]
        public required string Email;
    }

    private sealed class PlainNode(List<PlainNode> children) : IEnumerable<PlainNode>
    {
        public IEnumerator<PlainNode> GetEnumerator() => children.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ClassifiedNode(string email, List<ClassifiedNode> children) : IEnumerable<ClassifiedNode>
    {
        [PrivateData]
        public string Email { get; } = email;

        public IEnumerator<ClassifiedNode> GetEnumerator() => children.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Shaped like a JSON token: an abstract type that enumerates values of its own type.
    private abstract class Token : IEnumerable<Token>
    {
        public abstract IEnumerator<Token> GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record TokenHolder(Token? Root);

    private sealed record Link(Link? Next, Customer? Leaf);

    private sealed class TreeNode
    {
        [PrivateData]
        public required string Email { get; init; }

        public TreeNode? Parent { get; init; }

        public List<TreeNode> Children { get; } = [];
    }

    private sealed class PlainTreeNode
    {
        public PlainTreeNode? Parent { get; init; }

        public List<PlainTreeNode> Children { get; } = [];
    }

    private sealed class Family
    {
        [PrivateData]
        public required string Email { get; init; }

        public List<Kid> Kids { get; } = [];
    }

    private sealed class Kid
    {
        public required Family Owner { get; init; }
    }

    private sealed record ClassifiedBatch([property: PrivateData] string Email, IReadOnlyList<string> Items)
        : IEnumerable<string>
    {
        public IEnumerator<string> GetEnumerator() => Items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record NestedCustomerBatch(Customer Owner, IReadOnlyList<string> Items) : IEnumerable<string>
    {
        public IEnumerator<string> GetEnumerator() => Items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class DualSequence(IReadOnlyCollection<Customer> customers)
        : IEnumerable<string>,
            IReadOnlyCollection<Customer>
    {
        public int Count => customers.Count;

        IEnumerator<string> IEnumerable<string>.GetEnumerator() => Enumerable.Empty<string>().GetEnumerator();

        IEnumerator<Customer> IEnumerable<Customer>.GetEnumerator() => customers.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => customers.GetEnumerator();
    }

    [PrivateData]
    private sealed class PrivateTokens : List<string>;

    private sealed record AuditRecord(IReadOnlyList<string> Values);

    private record BaseCustomerWithProperty([property: PrivateData] string Email);

    private sealed record HidingCustomer : BaseCustomerWithProperty
    {
        public HidingCustomer(string baseEmail, string derivedEmail, string plan)
            : base(baseEmail)
        {
            Email = derivedEmail;
            Plan = plan;
        }

        public string Plan { get; }

        public new string Email { get; }
    }

    private record BaseCustomerWithParameter([PrivateData] string Email);

    private sealed record HidingParamCustomer : BaseCustomerWithParameter
    {
        public HidingParamCustomer(string baseEmail, string derivedEmail)
            : base(baseEmail)
        {
            Email = derivedEmail;
        }

        public new string Email { get; }
    }

    private record BaseNestedRecord(Customer Payload);

    private sealed record HidingNestedRecord : BaseNestedRecord
    {
        public HidingNestedRecord(Customer secret, string payload)
            : base(secret)
        {
            Payload = payload;
        }

        public new string Payload { get; }
    }

    private record BasePlainRecord(string Label);

    private sealed record HidingPlainRecord : BasePlainRecord
    {
        public HidingPlainRecord(string baseLabel, string derivedLabel)
            : base(baseLabel)
        {
            Label = derivedLabel;
        }

        public new string Label { get; }
    }

    private readonly record struct CustomerStruct([property: PrivateData] string Email, string Tier);

    private record struct MutableCustomerStruct([property: PrivateData] string Email, string Tier);

    private readonly record struct CustomToStringRecordStruct([property: PrivateData] string Email, string Tier)
    {
        public override string ToString() => Email;
    }

    private struct PlainClassifiedStruct
    {
        [PrivateData]
        public required string Email { get; init; }
    }

    private sealed record ClassifiedSequenceMember([property: PrivateData] IEnumerable<string> Rows);

    private sealed class SecretToStringSequence(IEnumerable<string> source) : IEnumerable<string>
    {
        public int Enumerations { get; private set; }

        public int ToStringCalls { get; private set; }

        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;

            return source.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString()
        {
            ToStringCalls++;

            return _Email;
        }
    }

    private sealed class CustomerBatch(Customer owner, IReadOnlyList<string> items) : IReadOnlyList<string>
    {
        public Customer Owner => owner;

        public int Count => items.Count;

        public string this[int index] => items[index];

        public IEnumerator<string> GetEnumerator() => items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class EmptyObjectBatch(Customer owner) : IReadOnlyList<object>
    {
        public Customer Owner => owner;

        public int Count => 0;

        public object this[int index] => throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<object> GetEnumerator() => Enumerable.Empty<object>().GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private class BaseWithCustomer(Customer owner)
    {
        public Customer Owner => owner;
    }

    private sealed class HidingSequence(Customer hiddenOwner, string visibleOwner, IReadOnlyList<string> items)
        : BaseWithCustomer(hiddenOwner),
            IReadOnlyList<string>
    {
        public new string Owner => visibleOwner;

        public int Count => items.Count;

        public string this[int index] => items[index];

        public IEnumerator<string> GetEnumerator() => items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class LazyCustomerBatch(Customer owner, IEnumerable<string> items) : IEnumerable<string>
    {
        public Customer Owner => owner;

        public int Enumerations { get; private set; }

        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;

            return items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private interface IHarmlessMeta
    {
        string Tag { get; }
    }

    private sealed class PlainHarmlessMeta : IHarmlessMeta
    {
        public string Tag => "plain";
    }

    private sealed class ClassifiedHarmlessMeta(string email) : IHarmlessMeta
    {
        public string Tag => "classified";

        [PrivateData]
        public string Email => email;
    }

    private sealed class OrderList(IHarmlessMeta meta) : List<Order>
    {
        public IHarmlessMeta Meta => meta;
    }

    private sealed class OrderSummary(IHarmlessMeta meta) : List<Order>
    {
        public IHarmlessMeta Meta => meta;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Count} orders");
    }

    private sealed class LazyTaggedSequence(IHarmlessMeta meta, IEnumerable<string> items) : IEnumerable<string>
    {
        public IHarmlessMeta Meta => meta;

        public int Enumerations { get; private set; }

        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;

            return items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private record BaseObjectRecord(object Payload);

    private sealed record HidingObjectRecord : BaseObjectRecord
    {
        public HidingObjectRecord(object hidden, string payload)
            : base(hidden)
        {
            Payload = payload;
        }

        public new string Payload { get; }
    }

    private sealed class SpanHolder(string text)
    {
        public ReadOnlySpan<char> Text => text;

        public override string ToString() => text;
    }

    private sealed class InterfacePrivateDataAttribute()
        : DataClassificationAttribute(HeadlessDataClassifications.Private);

    [InterfacePrivateData]
    private interface IPrivateType
    {
        string Raw { get; }
    }

    private interface IDerivedPrivateType : IPrivateType;

    private sealed class InterfaceClassifiedValue(string raw) : IPrivateType
    {
        public string Raw => raw;

        public override string ToString() => raw;
    }

    private sealed class DerivedInterfaceClassifiedValue(string raw) : IDerivedPrivateType
    {
        public string Raw => raw;

        public override string ToString() => raw;
    }

    private interface IHasPrivateEmail
    {
        [PrivateData]
        string Email { get; }
    }

    private sealed record InterfaceEmailRecord(string Email, string Tier) : IHasPrivateEmail;

    private sealed class ExplicitInterfaceEmail(string email) : IHasPrivateEmail
    {
        internal int ToStringCalls { get; private set; }

        public string Tier => "gold";

        string IHasPrivateEmail.Email => email;

        public override string ToString()
        {
            ToStringCalls++;

            return email;
        }
    }

    private interface IHasDefaultPrivateEmail
    {
        [PrivateData]
        string Email => _Email;
    }

    private sealed class DefaultInterfaceEmail : IHasDefaultPrivateEmail
    {
        internal int ToStringCalls { get; private set; }

        public string Tier => "gold";

        public override string ToString()
        {
            ToStringCalls++;

            return ((IHasDefaultPrivateEmail)this).Email;
        }
    }

    private class BaseWithClassifiedIndexer(string email)
    {
        [PrivateData]
        public string this[int index] => email;
    }

    private sealed class DerivedFromClassifiedIndexer(string email) : BaseWithClassifiedIndexer(email)
    {
        internal int ToStringCalls { get; private set; }

        public string Tier => "gold";

        public override string ToString()
        {
            ToStringCalls++;

            return this[0];
        }
    }

    private class BaseWithPrivateProperty(string email)
    {
        [PrivateData]
        protected string Email => email;
    }

    private sealed class DerivedWithPrivateProperty(string email) : BaseWithPrivateProperty(email)
    {
        internal int ToStringCalls { get; private set; }

        public string Tier => "gold";

        public override string ToString()
        {
            ToStringCalls++;

            return Email;
        }
    }

    private class BaseWithPrivateField(string email)
    {
        [PrivateData]
        private readonly string _email = email;

        protected string ReadEmail() => _email;
    }

    private sealed class DerivedWithPrivateField(string email) : BaseWithPrivateField(email)
    {
        internal int ToStringCalls { get; private set; }

        public string Tier => "gold";

        public override string ToString()
        {
            ToStringCalls++;

            return ReadEmail();
        }
    }

    private interface IUnclassifiedEmail
    {
        string Email { get; }
    }

    private sealed class ClassifiedExplicitImplementation(string email) : IUnclassifiedEmail
    {
        internal int ToStringCalls { get; private set; }

        public string Tier => "gold";

        [PrivateData]
        string IUnclassifiedEmail.Email => email;

        public override string ToString()
        {
            ToStringCalls++;

            return email;
        }
    }

    private sealed record MemoryHolder(ReadOnlyMemory<Customer> Items);

    private sealed class ThrowingNestedHolder(Customer owner)
    {
        public Customer Owner => throw new InvalidOperationException("boom");

        public string Tier => "gold";

        internal int ToStringCalls { get; private set; }

        public override string ToString()
        {
            ToStringCalls++;

            return owner.Email;
        }
    }

    private sealed class PersistentBag(IReadOnlyCollection<string> source)
        : IReadOnlyCollection<string>,
            ICollection,
            NHibernate.Collection.IPersistentCollection
    {
        public int Enumerations { get; private set; }

        public bool WasInitialized => false;

        public int Count => source.Count;

        public bool IsSynchronized => false;

        public object SyncRoot => this;

        public void CopyTo(Array array, int index) => throw new NotSupportedException();

        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;

            return source.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CustomLazy<T>(Func<T> factory) : Lazy<T>(factory);

    private sealed class CustomerLazy(Func<Customer> factory) : Lazy<Customer>(factory);

    private sealed class ScopeCapturingProvider : ILoggerProvider
    {
        public List<object> Scopes { get; } = [];

        public ILogger CreateLogger(string categoryName) => new ScopeCapturingLogger(Scopes);

        public void Dispose() { }

        private sealed class ScopeCapturingLogger(List<object> scopes) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                scopes.Add(state);

                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) { }
        }
    }

    private sealed class StarRedactor : Redactor
    {
        public override int GetRedactedLength(ReadOnlySpan<char> input) => 5;

        public override int Redact(ReadOnlySpan<char> source, Span<char> destination)
        {
            "*****".AsSpan().CopyTo(destination);

            return 5;
        }
    }
}
