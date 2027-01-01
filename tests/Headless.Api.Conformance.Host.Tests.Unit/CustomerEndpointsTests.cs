// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ConformanceHost;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Drives the request shapes of a business API through the conformance host: what each one answers on success, its main
/// refusal, and the operation its document publishes.
/// </summary>
public sealed class CustomerEndpointsTests : TestBase
{
    [Fact]
    public async Task should_page_with_the_declared_default_and_optional_and_repeated_values()
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        await _CreateAsync(client, "Contoso", "retail", "north");
        await _CreateAsync(client, "Fabrikam", "retail");

        var all = await client.GetFromJsonAsync<JsonObject>("/customers", AbortToken);
        ((int)all!["page"]!).Should().Be(1);
        ((int)all["size"]!).Should().Be(20);
        ((int)all["total"]!).Should().Be(2);

        var filtered = await client.GetFromJsonAsync<JsonObject>(
            "/customers?tags=retail&tags=north&size=5&page=1",
            AbortToken
        );
        ((int)filtered!["size"]!).Should().Be(5);
        filtered["items"]!.AsArray().Select(x => (string?)x!["name"]).Should().Equal("Contoso");

        var searched = await client.GetFromJsonAsync<JsonObject>("/customers?search=fab", AbortToken);
        searched!["items"]!.AsArray().Select(x => (string?)x!["name"]).Should().Equal("Fabrikam");

        using var malformed = await client.GetAsync("/customers?size=many", AbortToken);
        await _ShouldBeProblemAsync(malformed, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_update_by_route_id_with_a_body_only_at_the_version_the_client_read()
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        var id = await _CreateAsync(client, "Contoso");

        using var read = await client.GetAsync($"/customers/{id}", AbortToken);
        var tag = read.Headers.ETag!.Tag;

        using var updated = await _PutAsync(client, id, tag);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        updated.Headers.ETag!.Tag.Should().NotBe(tag);
        var customer = await updated.Content.ReadFromJsonAsync<JsonObject>(AbortToken);
        ((Guid)customer!["id"]!).Should().Be(id);
        ((string?)customer["name"]).Should().Be("Contoso Ltd");

        using var stale = await _PutAsync(client, id, tag);
        await _ShouldBeProblemAsync(stale, HttpStatusCode.PreconditionFailed);

        using var untagged = await _PutAsync(client, id, ifMatch: null);
        await _ShouldBeProblemAsync(untagged, HttpStatusCode.PreconditionRequired);
    }

    [Fact]
    public async Task should_run_a_write_that_has_only_a_route_value()
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        var id = await _CreateAsync(client, "Contoso");

        using var archived = await client.PostAsync($"/customers/{id}/archive", content: null, AbortToken);
        archived.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var customer = await client.GetFromJsonAsync<JsonObject>($"/customers/{id}", AbortToken);
        ((string?)customer!["status"]).Should().BeEquivalentTo("Archived");

        using var missing = await client.PostAsync($"/customers/{Guid.NewGuid()}/archive", content: null, AbortToken);
        await _ShouldBeProblemAsync(missing, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_accept_an_export_and_name_where_to_download_it()
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        var id = await _CreateAsync(client, "Contoso");

        using var accepted = await client.PostAsync($"/customers/{id}/export", content: null, AbortToken);
        accepted.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var answer = JsonNode.Parse(await accepted.Content.ReadAsStringAsync(AbortToken))!;
        ((string?)answer["data"]!["customerId"]).Should().Be($"{id}");
        using var export = await client.GetAsync(accepted.Headers.Location, AbortToken);
        export.StatusCode.Should().Be(HttpStatusCode.OK);

        using var missing = await client.PostAsync($"/customers/{Guid.NewGuid()}/export", content: null, AbortToken);
        await _ShouldBeProblemAsync(missing, HttpStatusCode.NotFound);
        missing.Headers.Location.Should().BeNull();
    }

    [Fact]
    public async Task should_read_a_form_whose_optional_input_is_blank_and_refuse_a_blank_required_one()
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        var id = await _CreateAsync(client, "Contoso");

        using var accepted = await _AttachAsync(client, id, title: "Contract", note: "");
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(AbortToken));
        var document = await accepted.Content.ReadFromJsonAsync<JsonObject>(AbortToken);
        ((string?)document!["title"]).Should().Be("Contract");
        ((string?)document["note"]).Should().BeNull();
        ((string?)document["fileName"]).Should().Be("contract.pdf");
        ((long)document["length"]!).Should().Be(3);

        using var refused = await _AttachAsync(client, id, title: "", note: "");
        await _ShouldBeProblemAsync(refused, HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("en", "Active", "Archived")]
    [InlineData("ar", "نشط", "مؤرشف")]
    public async Task should_answer_the_lookup_in_the_requested_language(
        string language,
        string active,
        string archived
    )
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);

        using var response = await client.GetAsync("/customers/statuses", AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Vary.Should().Contain("Accept-Language");
        var lookup = await response.Content.ReadFromJsonAsync<JsonObject>(AbortToken);
        lookup!["items"]!.AsArray().Select(x => (string?)x!["displayName"]).Should().Equal(active, archived);
    }

    [Fact]
    public async Task should_download_a_file_and_answer_a_problem_for_a_missing_customer()
    {
        await using var host = _StartHost();
        using var client = await _CreateSignedInClientAsync(host);
        var id = await _CreateAsync(client, "Contoso");

        using var export = await client.GetAsync($"/customers/{id}/export", AbortToken);
        export.StatusCode.Should().Be(HttpStatusCode.OK);
        export.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        export.Content.Headers.ContentDisposition!.FileName.Should().Be($"customer-{id:N}.json");
        (await export.Content.ReadAsStringAsync(AbortToken)).Should().Contain("Contoso");

        using var missing = await client.GetAsync($"/customers/{Guid.NewGuid()}/export", AbortToken);
        await _ShouldBeProblemAsync(missing, HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("PUT", "/customers/0197f0a4-7b9a-7c39-8f0e-3a6d5f1c2b4e")]
    [InlineData("POST", "/customers/0197f0a4-7b9a-7c39-8f0e-3a6d5f1c2b4e/documents")]
    public async Task should_refuse_an_anonymous_write_before_its_content_type(string method, string path)
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = new StringContent("x", Encoding.UTF8, "text/plain"),
        };

        using var response = await client.SendAsync(request, AbortToken);

        await _ShouldBeProblemAsync(response, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_publish_each_operation()
    {
        await using var host = _StartHost();
        using var client = host.CreateClient();

        var document = await client.GetFromJsonAsync<JsonObject>("/openapi/v1.json", AbortToken);

        var paths = document!["paths"]!;
        _Parameters(paths["/customers"]!["get"]!)
            .Should()
            .BeEquivalentTo("query search", "query size", "query tags", "query page");

        var update = paths["/customers/{id}"]!["put"]!;
        _Parameters(update).Should().BeEquivalentTo("path id", "header If-Match");
        _ContentTypes(update["requestBody"]).Should().Equal("application/json");
        ((string?)update["x-headless-entity-tag-source"])
            .Should()
            .Be((string?)paths["/customers/{id}"]!["get"]!["operationId"]);

        var archive = paths["/customers/{id}/archive"]!["post"]!;
        _Parameters(archive).Should().Equal("path id");
        archive["requestBody"].Should().BeNull();
        archive["responses"]!["204"].Should().NotBeNull();

        var attach = paths["/customers/{id}/documents"]!["post"]!;
        _ContentTypes(attach["requestBody"]).Should().Contain("multipart/form-data");

        paths["/customers/statuses"]!["get"]!["responses"]!["200"].Should().NotBeNull();
        paths["/customers/{id}/export"]!["get"]!["responses"]!["200"].Should().NotBeNull();
    }

    [Fact]
    public async Task should_map_only_valid_endpoints()
    {
        await using var host = _StartHost();

        var act = () =>
            EndpointAssertions.ShouldBeValid(host.Services, static options =>
                options.RequireErrorCodes(typeof(CustomerEndpoints).Assembly)
            );

        act.Should().NotThrow();
    }

    private static ConformanceHostFactory _StartHost()
    {
        var host = new ConformanceHostFactory(accessTokenLifetime: "00:10:00");
        host.UseKestrel();
        host.StartServer();

        return host;
    }

    private static async Task<HttpClient> _CreateSignedInClientAsync(ConformanceHostFactory host)
    {
        var client = host.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/auth/sign-in",
            new { userName = "conformance", password = "conformance-password" },
            AbortToken
        );
        var token = (await response.Content.ReadFromJsonAsync<JsonObject>(AbortToken))!["accessToken"];
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string?)token);

        return client;
    }

    private static async Task<Guid> _CreateAsync(HttpClient client, string name, params string[] tags)
    {
        using var response = await client.PostAsJsonAsync("/customers", new { name, tags }, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(AbortToken));

        return (Guid)(await response.Content.ReadFromJsonAsync<JsonObject>(AbortToken))!["id"]!;
    }

    private static async Task<HttpResponseMessage> _PutAsync(HttpClient client, Guid id, string? ifMatch)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/customers/{id}")
        {
            Content = JsonContent.Create(new { name = "Contoso Ltd", tags = Array.Empty<string>() }),
        };

        if (ifMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return await client.SendAsync(request, AbortToken);
    }

    private static async Task<HttpResponseMessage> _AttachAsync(HttpClient client, Guid id, string title, string note)
    {
        using var file = new ByteArrayContent([1, 2, 3]);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        using var form = new MultipartFormDataContent
        {
            { new StringContent(title), "Title" },
            { new StringContent(note), "Note" },
            { file, "File", "contract.pdf" },
        };

        return await client.PostAsync($"/customers/{id}/documents", form, AbortToken);
    }

    private static async Task _ShouldBeProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        response.StatusCode.Should().Be(status, await response.Content.ReadAsStringAsync(AbortToken));
        (response.Content.Headers.ContentType?.MediaType).Should().Be("application/problem+json");
    }

    private static string[] _Parameters(JsonNode operation) =>
        [.. (operation["parameters"]?.AsArray() ?? []).Select(x => $"{(string)x!["in"]!} {(string)x["name"]!}")];

    private static string[] _ContentTypes(JsonNode? body) =>
        [.. body!["content"]!.AsObject().Select(static x => x.Key)];
}
