// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Generator.Primitives;
using Headless.Primitives;
using Headless.Testing.Tests;

#pragma warning disable HF3006 // The constructor and the key it forms are what these tests prove, so each test shows its own declaration.
namespace Tests;

public sealed class CacheEntryTests : TestBase
{
    private static readonly Guid _Guid = Guid.Parse("8F14E45F-CEEA-467A-9575-3A3A0C1B0F2B");

    [Fact]
    public void should_join_the_name_a_colon_and_the_key()
    {
        _Key("orders", "abc-1").Should().Be("orders:abc-1");
        _Key("geo:districts", 5).Should().Be("geo:districts:5");
        _Key("geo:districts", long.MaxValue).Should().Be("geo:districts:9223372036854775807");
        _Key("orders", _Guid).Should().Be("orders:8f14e45f-ceea-467a-9575-3a3a0c1b0f2b");
        _Key("orders", DayOfWeek.Friday).Should().Be("orders:Friday");
        _Key("orders", 'x').Should().Be("orders:x");
    }

    [Fact]
    public void should_form_a_generated_id_as_its_value()
    {
        _Key("users", new UserId("u-1")).Should().Be("users:u-1");
        _Key("orders", new OrderId(_Guid)).Should().Be("orders:8f14e45f-ceea-467a-9575-3a3a0c1b0f2b");
        _Key("invoices", new InvoiceId(42)).Should().Be("invoices:42");

        var masked = new MaskedId("full-value");
        masked.ToString().Should().Be("**********");
        _Key("secrets", masked).Should().Be("secrets:full-value");
    }

    [Fact]
    public void should_form_an_id_that_wraps_another_id_as_the_innermost_value()
    {
        _Key("users", new GuestId("u-1")).Should().Be("users:u-1");

        // One tick apart: the default text of a date drops it, and the two would share an entry.
        var first = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var opened = new CacheEntry<OpenedAt, string>("opened");
        opened.GetKey(new(first)).Should().Be("opened:2026-01-02T03%3A04%3A05.0000000Z");
        opened.GetKey(new(first.AddTicks(1))).Should().Be("opened:2026-01-02T03%3A04%3A05.0000001Z");
    }

    [Fact]
    public void should_keep_the_text_a_numeric_id_declares()
    {
        var salary = new Salary(5000);

        $"{salary}".Should().Be("####", "an interpolated string must not write the number the type hides");

        FluentActions
#pragma warning disable HF3005 // The declaration the constructor refuses is what this test proves.
            .Invoking(() => new CacheEntry<Salary, string>("salaries"))
#pragma warning restore HF3005
            .Should()
            .Throw<ArgumentException>();
    }

    [Fact]
    public void should_form_a_composite_key_with_its_function()
    {
        var entry = new CacheEntry<(int Year, string Region), string>("sales", key => $"{key.Year}/{key.Region}");

        entry.Name.Should().Be("sales");
        entry.GetKey((2026, "north")).Should().Be("sales:2026/north");
    }

    [Theory]
    [InlineData("ar-EG")]
    [InlineData("fa-IR")]
    [InlineData("sv-SE")]
    [InlineData("de-DE")]
    public void should_form_the_same_key_in_every_culture(string culture)
    {
        var when = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 89, TimeSpan.FromHours(2));
        var composite = new CacheEntry<(int Id, decimal Rate), string>("rates", key => $"{key.Id}/{key.Rate}");
        string[] expected = ["n:-42", "n:-1.5", "n:-42", "n:2026-03-04T05%3A06%3A07.0890000+02%3A00", "rates:-1/-2.5"];

        var previous = CultureInfo.CurrentCulture;
        var used = CultureInfo.GetCultureInfo(culture);
        CultureInfo.CurrentCulture = used;

        try
        {
            string[] formed =
            [
                _Key("n", -42),
                _Key("n", -1.5m),
                _Key("n", new InvoiceId(-42)),
                _Key("n", when),
                composite.GetKey((-1, -2.5m)),
            ];

            formed.Should().Equal(expected);
            CultureInfo.CurrentCulture.Should().BeSameAs(used, "the caller's culture is restored");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void should_restore_the_culture_when_the_function_throws()
    {
        var entry = new CacheEntry<int, string>("n", _ => throw new InvalidOperationException("no key"));
        var previous = CultureInfo.CurrentCulture;
        var used = CultureInfo.GetCultureInfo("ar-EG");
        CultureInfo.CurrentCulture = used;

        try
        {
            FluentActions.Invoking(() => entry.GetKey(1)).Should().Throw<InvalidOperationException>();

            CultureInfo.CurrentCulture.Should().BeSameAs(used);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void should_keep_every_part_of_a_date_or_a_time()
    {
        var time = new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc);

        _Key("d", time).Should().NotBe(_Key("d", time.AddTicks(1)));
        _Key("d", new DateTimeOffset(time)).Should().NotBe(_Key("d", new DateTimeOffset(time).AddTicks(1)));
        _Key("d", TimeOnly.FromDateTime(time)).Should().NotBe(_Key("d", TimeOnly.FromDateTime(time.AddSeconds(1))));
        _Key("d", DateOnly.FromDateTime(time)).Should().Be("d:2026-03-04");
    }

    [Fact]
    public void should_never_form_one_string_from_two_different_keys()
    {
        // Each pair joins to the same text when the key part is not escaped.
        _Key("a", "b:c").Should().Be("a:b%3Ac").And.NotBe(_Key("a:b", "c"));
        _Key("a", "b%3Ac").Should().Be("a:b%253Ac").And.NotBe(_Key("a", "b:c"));

        var pair = new CacheEntry<(string, string), string>("a", key => $"{key.Item1}:{key.Item2}");
        pair.GetKey(("b", "c")).Should().NotBe(_Key("a:b", "c"));
    }

    [Fact]
    public void should_refuse_a_colon_in_the_name_of_a_key_that_takes_no_value()
    {
        new CacheEntry<string>("countries").Name.Should().Be("countries");

        FluentActions
#pragma warning disable HF3005 // The declaration the constructor refuses is what this test proves.
            .Invoking(() => new CacheEntry<string>("geo:countries"))
#pragma warning restore HF3005
            .Should()
            .Throw<ArgumentException>()
            .WithMessage("*cannot contain ':'*'geo.countries'*");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void should_refuse_a_blank_name_and_a_blank_key(string blank)
    {
        FluentActions.Invoking(() => new CacheEntry<int, string>(blank)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => new CacheEntry<string>(blank)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => _Key("n", blank)).Should().Throw<ArgumentException>().WithMessage("*'n'*empty*");
        FluentActions
            .Invoking(() => new CacheEntry<int, string>("n", _ => blank).GetKey(1))
            .Should()
            .Throw<ArgumentException>();
        FluentActions.Invoking(() => _Key("n", (string)null!)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_refuse_a_key_type_with_no_text_form_and_no_function()
    {
        FluentActions
#pragma warning disable HF3005 // The declaration the constructor refuses is what this test proves.
            .Invoking(() => new CacheEntry<Coordinates, string>("points"))
#pragma warning restore HF3005
            .Should()
            .Throw<ArgumentException>()
            .WithMessage("*'points'*Coordinates*function*");
    }

    [Fact]
    public void should_allocate_only_the_final_string()
    {
        _Measure(new CacheEntry<string, string>("orders:by-id"), "abc-123456");
        _Measure(new CacheEntry<int, string>("orders:by-id"), 1_234_567);
        _Measure(new CacheEntry<long, string>("orders:by-id"), 9_007_199_254_740_993L);
        _Measure(new CacheEntry<Guid, string>("orders:by-id"), _Guid);
        _Measure(new CacheEntry<UserId, string>("orders:by-id"), new UserId("u-1"));
        _Measure(new CacheEntry<OrderId, string>("orders:by-id"), new OrderId(_Guid));
        _Measure(new CacheEntry<InvoiceId, string>("orders:by-id"), new InvoiceId(42));
    }

    private static void _Measure<TKey>(CacheEntry<TKey, string> entry, TKey key)
        where TKey : notnull
    {
        const int calls = 1_000;
        var expected = entry.GetKey(key);

        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < calls; i++)
        {
            GC.KeepAlive(new string(expected.AsSpan()));
        }

        var stringOnly = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < calls; i++)
        {
            GC.KeepAlive(entry.GetKey(key));
        }

        var formed = GC.GetAllocatedBytesForCurrentThread() - before;

        formed.Should().Be(stringOnly, "a {0} key costs its string and nothing else", typeof(TKey).Name);
    }

    private static string _Key<TKey>(string name, TKey key)
        where TKey : notnull
    {
        return new CacheEntry<TKey, string>(name).GetKey(key);
    }

    private sealed record Coordinates(double Latitude, double Longitude);
}

public readonly partial struct OrderId : IPrimitive<Guid>
{
    public static PrimitiveValidationResult Validate(Guid value) => PrimitiveValidationResult.Ok;
}

public readonly partial struct InvoiceId : IPrimitive<long>
{
    public static PrimitiveValidationResult Validate(long value) => PrimitiveValidationResult.Ok;
}

/// <summary>An ID whose display text hides its value.</summary>
public sealed partial class MaskedId : IPrimitive<string>
{
    public static PrimitiveValidationResult Validate(string value) => PrimitiveValidationResult.Ok;

    private static string ToString(string value) => new('*', value.Length);
}

public sealed partial class GuestId : IPrimitive<UserId>
{
    public static PrimitiveValidationResult Validate(UserId value) => PrimitiveValidationResult.Ok;
}

public readonly partial struct Moment : IPrimitive<DateTime>
{
    public static PrimitiveValidationResult Validate(DateTime value) => PrimitiveValidationResult.Ok;
}

public readonly partial struct OpenedAt : IPrimitive<Moment>
{
    public static PrimitiveValidationResult Validate(Moment value) => PrimitiveValidationResult.Ok;
}

/// <summary>A number whose text hides its value.</summary>
public readonly partial struct Salary : IPrimitive<int>
{
    public static PrimitiveValidationResult Validate(int value) => PrimitiveValidationResult.Ok;

    private static string ToString(int value) => new('#', value.ToString(CultureInfo.InvariantCulture).Length);
}
