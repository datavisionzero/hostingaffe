using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hostingaffe.Domain.Identities;
using Hostingaffe.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Hostingaffe.IntegrationTests;

/// <summary>
/// <c>Idempotency-Key</c> on every write (<c>docs/api.md</c>): a replay is
/// answered from the store and creates nothing, a reuse for another request is
/// refused, and keys of different identities never meet.
/// </summary>
[Collection(nameof(PostgresCollection))]
public sealed class IdempotencyTests(PostgresFixture postgres)
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_create_replayed_with_the_same_key_returns_the_same_page_and_creates_nothing()
    {
        await using var instance = await AnInstance.BootstrappedAsync(postgres);
        using var admin = instance.ClientWith(AnInstance.BootstrapToken);
        var body = new { slug = "architecture", title = "Architecture", body = "# The four layers" };

        using var first = await Send(admin, HttpMethod.Post, "/api/pages", body, "create-architecture");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var firstBody = await first.Content.ReadAsStringAsync(Ct);

        using var replay = await Send(admin, HttpMethod.Post, "/api/pages", body, "create-architecture");
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        // The same answer — structurally: the store is jsonb, which spells its JSON its own way.
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(firstBody), JsonNode.Parse(await replay.Content.ReadAsStringAsync(Ct))));
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotent-Replayed")));

        Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/pages", Ct)).EnumerateArray());

        // The same key with a different body is a reuse, not a replay.
        var mismatch = await Refusals.Problem(
            await Send(admin, HttpMethod.Post, "/api/pages", new { slug = "other", title = "Other" }, "create-architecture"),
            HttpStatusCode.Conflict, "idempotency-mismatch");
        Assert.Contains("create-architecture", mismatch.GetProperty("detail").GetString(), StringComparison.Ordinal);

        // A fresh key creates again.
        using var fresh = await Send(
            admin, HttpMethod.Post, "/api/pages", new { slug = "onboarding", title = "Onboarding" }, "create-onboarding");
        Assert.Equal(HttpStatusCode.Created, fresh.StatusCode);
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/pages", Ct)).EnumerateArray().Count());
    }

    [Fact]
    public async Task Keys_of_different_identities_never_meet_and_a_refusal_is_replayed_too()
    {
        await using var instance = await AnInstance.BootstrappedAsync(postgres);
        using var admin = instance.ClientWith(AnInstance.BootstrapToken);
        using var other = instance.ClientWith(await instance.AddActiveUserAsync("other"));

        using var mine = await Send(admin, HttpMethod.Post, "/api/pages", new { slug = "mine", title = "Mine" }, "shared-key");
        using var theirs = await Send(other, HttpMethod.Post, "/api/pages", new { slug = "theirs", title = "Theirs" }, "shared-key");
        Assert.Equal(HttpStatusCode.Created, mine.StatusCode);
        Assert.Equal(HttpStatusCode.Created, theirs.StatusCode);
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/pages", Ct)).EnumerateArray().Count());

        // A refused write is kept and replayed as the same refusal.
        var bad = new { slug = "", title = "" };
        await Refusals.Problem(
            await Send(admin, HttpMethod.Post, "/api/pages", bad, "bad-key"), HttpStatusCode.BadRequest, "validation");
        using var replayed = await Send(admin, HttpMethod.Post, "/api/pages", bad, "bad-key");
        Assert.Equal(HttpStatusCode.BadRequest, replayed.StatusCode);
        Assert.Equal("application/problem+json", replayed.Content.Headers.ContentType?.MediaType);
        Assert.Equal("true", Assert.Single(replayed.Headers.GetValues("Idempotent-Replayed")));

        // A key on a read is ignored; an overlong key is refused; a key without a caller changes nothing about the 401.
        using var read = await Send(admin, HttpMethod.Get, "/api/pages", null, "shared-key");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        await Refusals.Problem(
            await Send(admin, HttpMethod.Post, "/api/pages", bad, new string('k', 201)), HttpStatusCode.BadRequest, "validation");
        using var anonymous = instance.ClientWith(null);
        using var refused = await Send(anonymous, HttpMethod.Post, "/api/pages", bad, "no-caller");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Theory]
    [InlineData("/api/tokens")]
    [InlineData("/api/agents")]
    [InlineData("/api/machines/example/token?rotate=true")]
    public async Task Concurrent_credential_requests_issue_once_and_store_only_a_receipt(string path)
    {
        await using var instance = await AnInstance.BootstrappedAsync(postgres);
        using var admin = instance.ClientWith(AnInstance.BootstrapToken);
        if (path.StartsWith("/api/machines", StringComparison.Ordinal))
        {
            using var machine = await admin.PostAsJsonAsync("/api/machines", new { key = "example", kind = "vps" }, Ct);
            machine.EnsureSuccessStatusCode();
        }

        var responses = await Task.WhenAll(
            Send(admin, HttpMethod.Post, path, new { }, "one-credential"),
            Send(admin, HttpMethod.Post, path, new { }, "one-credential"));
        using var success = responses.Single(r => r.StatusCode == HttpStatusCode.Created);
        using var repeat = responses.Single(r => r.StatusCode == HttpStatusCode.Gone);
        var issued = await success.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True((path == "/api/agents" ? issued.GetProperty("token") : issued).TryGetProperty("secret", out _));
        Assert.Equal("true", Assert.Single(repeat.Headers.GetValues("Idempotent-Replayed")));
        await Refusals.Problem(repeat, HttpStatusCode.Gone, "secret-expired");

        await using var db = Migrated.ContextFor(instance.ConnectionString);
        var receipt = await db.Idempotency.SingleAsync(Ct);
        Assert.Null(receipt.Body);
        Assert.Equal(410, receipt.Status);
        Assert.Equal(path.Contains("/machines/", StringComparison.Ordinal) ? 1 : 2, await db.Tokens.CountAsync(Ct));
        Assert.Equal(path.Contains("/machines/", StringComparison.Ordinal) ? 1 : 0, await db.MachineTokens.CountAsync(Ct));
        await Refusals.Problem(await Send(admin, HttpMethod.Post, "/api/pages", new { }, "one-credential"),
            HttpStatusCode.Conflict, "idempotency-mismatch");
    }

    [Fact]
    public async Task The_upgrade_scrubs_existing_credential_responses_and_keeps_regular_responses()
    {
        await using var db = Migrated.ContextFor(await postgres.CreateDatabaseAsync());
        var migrator = db.Database.GetService<IMigrator>();
        await migrator.MigrateAsync("20261201195144_TheInstanceAuthorizesMcpClients", Ct);
        var now = DateTimeOffset.UtcNow;
        var user = User.Create("operator", "operator@example.test", true, now);
        db.Users.Add(user);
        db.Idempotency.AddRange(
            IdempotencyRecord.Of(user.Id, "first", new byte[32], 201, """{"prefix":"sample","secret":"example"}""", now),
            IdempotencyRecord.Of(user.Id, "second", new byte[32], 201, """{"token":{"secret":"example"}}""", now),
            IdempotencyRecord.Of(user.Id, "third", new byte[32], 200, """{"device_code":"example"}""", now),
            IdempotencyRecord.Of(user.Id, "file", new byte[32], 201, """{"content":"secret"}""", now));
        await db.SaveChangesAsync(Ct);
        await migrator.MigrateAsync(cancellationToken: Ct);

        var rows = await db.Idempotency.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(3, rows.Count(r => r.Status == 410 && r.Body is null));
        Assert.Contains("secret", rows.Single(r => r.Key == "file").Body, StringComparison.Ordinal);
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url, object? body, string key)
    {
        var request = new HttpRequestMessage(method, url) { Content = body is null ? null : JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        return client.SendAsync(request, Ct);
    }
}
