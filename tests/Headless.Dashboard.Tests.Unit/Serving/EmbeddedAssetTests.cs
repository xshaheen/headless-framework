// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Tests.Serving.Fixtures;

namespace Tests.Serving;

public sealed class EmbeddedAssetTests : TestBase
{
    private const string _EntryPath = "/headless/assets/shell-a1b2c3.js";

    [Fact]
    public async Task should_serve_a_hashed_asset_as_immutable_for_a_year()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(_EntryPath, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(365));
        response.Headers.CacheControl.ToString().Should().Contain("immutable");
        response.Headers.ETag.Should().NotBeNull();
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain("identity");
    }

    [Fact]
    public async Task should_serve_the_brotli_file_when_the_request_accepts_br()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var response = await _GetAsync(client, _EntryPath, "gzip, deflate, br");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentEncoding.Should().Equal("br");
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/javascript");
        response.Headers.Vary.Should().Contain("Accept-Encoding");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().StartWith("brotli body");
    }

    [Fact]
    public async Task should_serve_the_gzip_file_when_the_request_accepts_only_gzip()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var response = await _GetAsync(client, _EntryPath, "gzip");

        response.Content.Headers.ContentEncoding.Should().Equal("gzip");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().StartWith("gzip body");
    }

    [Theory]
    [InlineData("br;q=0, gzip;q=0")]
    [InlineData("identity")]
    public async Task should_serve_the_file_itself_when_the_request_accepts_no_compressed_sibling(string acceptEncoding)
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var response = await _GetAsync(client, _EntryPath, acceptEncoding);

        response.Content.Headers.ContentEncoding.Should().BeEmpty();
        response.Headers.Vary.Should().Contain("Accept-Encoding");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain("identity");
    }

    [Fact]
    public async Task should_answer_304_when_if_none_match_names_the_served_etag()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();
        using var first = await _GetAsync(client, _EntryPath, "br");
        using var request = new HttpRequestMessage(HttpMethod.Get, _EntryPath);
        request.Headers.AcceptEncoding.ParseAdd("br");
        request.Headers.IfNoneMatch.Add(first.Headers.ETag!);

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        response.Headers.ETag.Should().Be(first.Headers.ETag);
    }

    [Fact]
    public async Task should_give_the_brotli_and_identity_files_different_etags()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var brotli = await _GetAsync(client, _EntryPath, "br");
        using var identity = await _GetAsync(client, _EntryPath, "identity");

        brotli.Headers.ETag.Should().NotBe(identity.Headers.ETag);
    }

    [Theory]
    [InlineData("/headless/assets/missing-000000.js")]
    [InlineData("/headless/assets/")]
    [InlineData("/headless/m/diag/manifest.json")]
    [InlineData("/headless/m/legacy/entry.js")]
    [InlineData("/headless/m/unknown/entry.js")]
    public async Task should_answer_404_when_no_servable_file_matches(string path)
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(path, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task should_serve_a_loaded_module_file_with_no_cache_when_unversioned_outside_hashed_folders()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/headless/m/diag/runs-4d5e6f.js", AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().BeNull();
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain("diag runs");
    }

    [Fact]
    public async Task should_version_each_module_url_by_its_content_when_the_document_lists_it()
    {
        await using var app = await ServingHost.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        var document = ServingHost.Parse(await client.GetStringAsync("/headless/", AbortToken));
        var diag = document
            .State!.Value.GetProperty("modules")
            .EnumerateArray()
            .Single(module => string.Equals(module.GetProperty("id").GetString(), "diag", StringComparison.Ordinal));
        var entry = diag.GetProperty("entry").GetString()!;
        using var entryResponse = await client.GetAsync(entry, AbortToken);

        entry.Should().StartWith("/headless/m/diag/entry.js?v=");
        entryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        entryResponse
            .Headers.ETag!.Tag.Should()
            .Be($"\"{entry[(entry.IndexOf('=', StringComparison.Ordinal) + 1)..]}\"");
        diag.GetProperty("routes")[0]
            .GetProperty("chunk")
            .GetString()
            .Should()
            .StartWith("/headless/m/diag/runs-4d5e6f.js?v=");
        diag.GetProperty("css")[0].GetString().Should().StartWith("/headless/m/diag/diag-1a2b3c.css?v=");
    }

    [Theory]
    [InlineData("assets/../shell.json")]
    [InlineData("./shell.json")]
    [InlineData("/shell.json")]
    [InlineData("assets\\shell-a1b2c3.js")]
    [InlineData("assets//shell-a1b2c3.js")]
    public void should_find_no_file_when_the_path_is_not_a_plain_relative_path(string path)
    {
        var assets = new EmbeddedAssetSet(
            new EmbeddedFileProvider(typeof(EmbeddedAssetTests).Assembly, "Tests.Serving.Fixtures.dist")
        );

        assets.Find(path).Should().BeNull();
        assets.Find("shell.json").Should().NotBeNull();
    }

    [Theory]
    [InlineData("manifest.json.")]
    [InlineData("manifest.json ")]
    [InlineData("manifest.json.br.")]
    [InlineData("manifest.json.gz ")]
    [InlineData("dir./index.js")]
    [InlineData("dir /index.js")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("assets/../shell.json")]
    public void should_not_query_file_provider_for_segments_ending_in_dot_or_space(string path)
    {
        var requested = new List<string>();
        var assets = new EmbeddedAssetSet(new RecordingFileProvider(requested));

        assets.Find(path).Should().BeNull();
        requested.Should().BeEmpty();
    }

    private static async Task<HttpResponseMessage> _GetAsync(HttpClient client, string path, string acceptEncoding)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);

        return await client.SendAsync(request, AbortToken);
    }

    [Theory]
    [InlineData("GET", "/headless/m/packed/manifest.json.br")]
    [InlineData("HEAD", "/headless/m/packed/manifest.json.br")]
    [InlineData("GET", "/headless/m/packed/manifest.json.gz")]
    [InlineData("HEAD", "/headless/m/packed/manifest.json.gz")]
    [InlineData("GET", "/headless/m/packed/Manifest.json.BR")]
    [InlineData("HEAD", "/headless/m/packed/Manifest.json.BR")]
    [InlineData("GET", "/headless/m/packed/index.js.br")]
    [InlineData("HEAD", "/headless/m/packed/index.js.br")]
    [InlineData("GET", "/headless/assets/shell-a1b2c3.js.br")]
    [InlineData("HEAD", "/headless/assets/shell-a1b2c3.js.br")]
    [InlineData("GET", "/headless/assets/shell-a1b2c3.js.gz")]
    [InlineData("HEAD", "/headless/assets/shell-a1b2c3.js.gz")]
    public async Task should_refuse_direct_requests_for_precompressed_files_with_404(string method, string path)
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.SignedOut);
        using var client = app.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Parse(method), path);

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task should_still_negotiate_brotli_for_module_index_when_direct_br_requests_are_refused()
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.SignedOut);
        using var client = app.GetTestClient();

        using var response = await _GetAsync(client, "/headless/m/packed/index.js", "br");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentEncoding.Should().Equal("br");
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("brotli-index-js");
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("br")]
    public async Task should_serve_matching_versioned_module_file_as_immutable(string acceptEncoding)
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.Operator);
        using var client = app.GetTestClient();
        var version = _VersionOf("index.js");

        using var response = await _GetAsync(client, $"/headless/m/packed/index.js?v={version}", acceptEncoding);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(365));
        response.Headers.CacheControl.ToString().Should().Contain("immutable");

        if (string.Equals(acceptEncoding, "br", StringComparison.Ordinal))
        {
            response.Content.Headers.ContentEncoding.Should().Equal("br");
            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("brotli-index-js");
        }
        else
        {
            response.Content.Headers.ContentEncoding.Should().BeEmpty();
            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("export default {};");
        }
    }

    [Theory]
    [InlineData("/headless/m/packed/index.js?v=wrong-version", "identity")]
    [InlineData("/headless/m/packed/index.js?v=wrong-version", "br")]
    [InlineData("/headless/m/packed/index.js?v=", "identity")]
    [InlineData("/headless/m/packed/index.js?v=", "br")]
    [InlineData("/headless/m/packed/chunks/route-1a2b3c.js?v=stale", "identity")]
    [InlineData("/headless/assets/shell-a1b2c3.js?v=stale", "br")]
    public async Task should_answer_404_no_store_when_version_query_does_not_match(string path, string acceptEncoding)
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.Operator);
        using var client = app.GetTestClient();

        using var response = await _GetAsync(client, path, acceptEncoding);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("br")]
    public async Task should_answer_404_no_store_when_version_query_is_repeated(string acceptEncoding)
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.Operator);
        using var client = app.GetTestClient();
        var version = _VersionOf("index.js");

        using var response = await _GetAsync(
            client,
            $"/headless/m/packed/index.js?v={version}&v={version}",
            acceptEncoding
        );

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData("/headless/assets/shell-a1b2c3.js", "identity")]
    [InlineData("/headless/assets/shell-a1b2c3.js", "br")]
    [InlineData("/headless/m/packed/chunks/route-1a2b3c.js", "identity")]
    [InlineData("/headless/m/packed/chunks/route-1a2b3c.js", "br")]
    [InlineData("/headless/m/packed/assets/icon-4d5e6f.svg", "identity")]
    [InlineData("/headless/m/packed/assets/icon-4d5e6f.svg", "br")]
    public async Task should_serve_unversioned_hashed_folder_files_as_immutable(string path, string acceptEncoding)
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.Operator);
        using var client = app.GetTestClient();

        using var response = await _GetAsync(client, path, acceptEncoding);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(365));
        response.Headers.CacheControl.ToString().Should().Contain("immutable");
    }

    [Theory]
    [InlineData("/headless/m/packed/index.js", "identity")]
    [InlineData("/headless/m/packed/index.js", "br")]
    [InlineData("/headless/m/packed/index.css", "identity")]
    [InlineData("/headless/m/packed/index.css", "br")]
    [InlineData("/headless/m/packed/custom.txt", "identity")]
    [InlineData("/headless/m/packed/custom.txt", "br")]
    public async Task should_serve_unversioned_fixed_name_files_with_no_cache_and_304_on_if_none_match(
        string path,
        string acceptEncoding
    )
    {
        await using var app = await _StartWithPackedModuleAsync(ServingHost.Operator);
        using var client = app.GetTestClient();

        using var first = await _GetAsync(client, path, acceptEncoding);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.CacheControl!.NoCache.Should().BeTrue();
        first.Headers.CacheControl.MaxAge.Should().BeNull();
        first.Headers.CacheControl.ToString().Should().NotContain("immutable");
        first.Headers.ETag.Should().NotBeNull();

        using var revalidate = new HttpRequestMessage(HttpMethod.Get, path);
        revalidate.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);
        revalidate.Headers.IfNoneMatch.Add(first.Headers.ETag!);

        using var second = await client.SendAsync(revalidate, AbortToken);

        second.StatusCode.Should().Be(HttpStatusCode.NotModified);
        second.Headers.CacheControl!.NoCache.Should().BeTrue();
        second.Headers.ETag.Should().Be(first.Headers.ETag);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("br")]
    public async Task should_serve_every_module_url_from_the_document_as_immutable(string acceptEncoding)
    {
        var session = ServingHost.Session(
            "operator",
            (
                "packed",
                new DashboardModuleAccess
                {
                    CanView = true,
                    CanOperate = true,
                    CanReadPayload = true,
                }
            )
        );
        await using var app = await _StartWithPackedModuleAsync(session);
        using var client = app.GetTestClient();

        var document = ServingHost.Parse(await client.GetStringAsync("/headless/", AbortToken));
        var module = document
            .State!.Value.GetProperty("modules")
            .EnumerateArray()
            .Single(item => string.Equals(item.GetProperty("id").GetString(), "packed", StringComparison.Ordinal));

        List<string> urls =
        [
            module.GetProperty("entry").GetString()!,
            .. module.GetProperty("css").EnumerateArray().Select(static item => item.GetString()!),
            .. module
                .GetProperty("routes")
                .EnumerateArray()
                .Select(static item => item.GetProperty("chunk").GetString()!),
        ];

        urls.Should().HaveCount(3);

        foreach (var url in urls)
        {
            using var response = await _GetAsync(client, url, acceptEncoding);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.Public.Should().BeTrue();
            response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromDays(365));
            response.Headers.CacheControl.ToString().Should().Contain("immutable");
        }
    }

    private static string _VersionOf(string subpath)
    {
        var set = new EmbeddedAssetSet(_CreatePackedModuleFiles());

        return set.Find(subpath)!.Version;
    }

    private static Task<WebApplication> _StartWithPackedModuleAsync(DashboardSessionSnapshot session)
    {
        return ServingHost.StartAsync(
            configure: dashboard => dashboard.AddModule<PackedModule, ServingModuleOptions>("packed"),
            session: session,
            beforeRouting: null,
            AbortToken
        );
    }

    private static InMemoryAssetFileProvider _CreatePackedModuleFiles()
    {
        const string manifest = """
            {
              "id": "packed",
              "sdkVersion": "1.0.0",
              "entry": "index.js",
              "product": "platform",
              "css": ["index.css"],
              "routes": [{ "path": "runs", "chunk": "chunks/route-1a2b3c.js" }]
            }
            """;

        return new InMemoryAssetFileProvider(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["manifest.json"] = manifest,
                ["manifest.json.br"] = "brotli-manifest",
                ["manifest.json.gz"] = "gzip-manifest",
                ["index.js"] = "export default {};",
                ["index.js.br"] = "brotli-index-js",
                ["index.css"] = "body { color: inherit; }",
                ["index.css.br"] = "brotli-index-css",
                ["chunks/route-1a2b3c.js"] = "export const route = 1;",
                ["chunks/route-1a2b3c.js.br"] = "brotli-route-chunk",
                ["assets/icon-4d5e6f.svg"] = "<svg></svg>",
                ["assets/icon-4d5e6f.svg.br"] = "brotli-icon",
                ["custom.txt"] = "custom module file",
                ["custom.txt.br"] = "brotli-custom",
            }
        );
    }

    private sealed class PackedModule : IDashboardModule
    {
        public string Id => "packed";

        public string DisplayName => "Packed";

        public DashboardModuleAssets Assets { get; } = new() { Files = _CreatePackedModuleFiles() };

        public void MapEndpoints(DashboardModuleEndpoints endpoints) { }
    }

    private sealed class InMemoryAssetFileProvider(IReadOnlyDictionary<string, string> files) : IFileProvider
    {
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IFileInfo GetFileInfo(string subpath)
        {
            var normalized = subpath.TrimStart('/');

            return files.TryGetValue(normalized, out var content)
                ? new InMemoryAssetFileInfo(Path.GetFileName(normalized), content)
                : new NotFoundFileInfo(subpath);
        }

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    private sealed class RecordingFileProvider(List<string> requested) : IFileProvider
    {
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IFileInfo GetFileInfo(string subpath)
        {
            requested.Add(subpath);
            return new NotFoundFileInfo(subpath);
        }

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }

    private sealed class InMemoryAssetFileInfo(string name, string content) : IFileInfo
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(content);

        public bool Exists => true;

        public long Length => _bytes.Length;

        public string? PhysicalPath => null;

        public string Name => name;

        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;

        public bool IsDirectory => false;

        public Stream CreateReadStream() => new MemoryStream(_bytes, writable: false);
    }
}
