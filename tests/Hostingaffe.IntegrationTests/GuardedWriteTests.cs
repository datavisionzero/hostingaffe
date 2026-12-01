using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Hostingaffe.IntegrationTests;

[Collection(nameof(PostgresCollection))]
public sealed class GuardedWriteTests(PostgresFixture postgres)
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("pages")]
    [InlineData("machines")]
    public async Task Of_two_writers_waiting_on_the_same_version_only_one_commits(string resource)
    {
        await using var instance = await AnInstance.BootstrappedAsync(postgres);
        using var admin = instance.ClientWith(AnInstance.BootstrapToken);
        var page = resource == "pages";
        var address = "/api/" + resource;
        using var created = await admin.PostAsJsonAsync<object>(address,
            page ? new { slug = "example", title = "Before" }
                : new { key = "example", kind = "vps", ports = new[] { new { port = 22, protocol = "tcp", scope = "public" } } }, Ct);
        var version = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("updated_at").GetString();

        Task<HttpResponseMessage> Edit(string text)
        {
            var request = new HttpRequestMessage(HttpMethod.Patch, address + "/example")
            {
                Content = JsonContent.Create<object>(page ? new { body = text }
                    : new { description = text, ports = new[] { new { port = 443, protocol = "tcp", scope = "public" } } }),
            };
            request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
            return admin.SendAsync(request, Ct);
        }

        // Hold both HTTP writers at the row lock until each completed its initial read.
        await using var db = Migrated.ContextFor(instance.ConnectionString);
        await using var hold = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlRawAsync(page ? "select id from page for update" : "select id from machine for update", Ct);
        var edits = Task.WhenAll(Edit("first"), Edit("second"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var observer = Migrated.ContextFor(instance.ConnectionString);
        while (await observer.Database.SqlQueryRaw<int>("""
            select count(*)::int as "Value" from pg_stat_activity where datname = current_database()
                and cardinality(pg_blocking_pids(pid)) > 0
            """).SingleAsync(timeout.Token) < 2)
        {
            await Task.Delay(20, timeout.Token);
        }
        await hold.CommitAsync(Ct);

        var replies = await edits;
        using var success = replies.Single(response => response.StatusCode == HttpStatusCode.OK);
        using var stale = replies.Single(response => response.StatusCode == HttpStatusCode.PreconditionFailed);
        var accepted = await success.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var problem = await Refusals.Problem(stale, HttpStatusCode.PreconditionFailed, "stale");
        if (!page)
            Assert.Equal(443, Assert.Single(problem.GetProperty("current").GetProperty("ports").EnumerateArray()).GetProperty("port").GetInt32());
        var field = page ? "body" : "description";
        Assert.Equal(accepted.GetProperty(field).GetString(), problem.GetProperty("current").GetProperty(field).GetString());
    }
}
