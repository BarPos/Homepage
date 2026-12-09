using System.Net;
using System.Text.RegularExpressions;
using Homepage.Accounts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Homepage.Tests;

/// <summary>Over HTTP: failed sign-ins in the audit log, blocking a network, unblocking it; headers for proxies.</summary>
[Collection("Postgres"), Trait("Category", "Postgres")]
public sealed class SignInHttpTests(PostgresFixture pg)
{
    private const string Password = "test-password-123";

    [Fact]
    public async Task FailuresAreDetailedAndBlockTheNetwork()
    {
        var cs = await pg.CreateDatabaseAsync();
        var data = Directory.CreateTempSubdirectory("homepage-test-").FullName;
        Environment.SetEnvironmentVariable("HOMEPAGE_ConnectionStrings__Default", cs);
        Environment.SetEnvironmentVariable("HOMEPAGE_Paths__Data", data);
        try
        {
            await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing"));
            using (var scope = app.Services.CreateScope())
                Assert.True((await scope.ServiceProvider.GetRequiredService<AccountService>().CreateAsync("admin", "Admin", Password, "test", makeAdmin: true)).Result.Ok);
            var admin = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            var token = Token(await admin.GetStringAsync("/admin/login"));
            await admin.PostAsync("/admin/login", Form(("__RequestVerificationToken", token), ("userName", "admin"), ("password", Password)));
            var dash = await admin.GetAsync("/admin");
            Assert.Equal(HttpStatusCode.OK, dash.StatusCode);
            // Cloudflare (and other proxies) must not rewrite the admin or htmx fragments: its email protection would break them
            Assert.Contains("no-transform", dash.Headers.CacheControl!.ToString());
            Assert.Contains("<!--email_off-->", await dash.Content.ReadAsStringAsync());
            var fragment = new HttpRequestMessage(HttpMethod.Get, "/search?q=x");
            fragment.Headers.Add("HX-Request", "true");
            Assert.Contains("no-transform", (await admin.SendAsync(fragment)).Headers.CacheControl?.ToString() ?? "");
            Assert.DoesNotContain("no-transform", (await admin.GetAsync("/")).Headers.CacheControl?.ToString() ?? "");
            var adminToken = Token(await dash.Content.ReadAsStringAsync());

            // someone guessing: an unknown name, then the admin's password
            var guesser = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
            var t = Token(await guesser.GetStringAsync("/admin/login"));
            async Task<HttpStatusCode> Try(string name, string password) =>
                (await guesser.PostAsync("/admin/login", Form(("__RequestVerificationToken", t), ("userName", name), ("password", password)))).StatusCode;
            Assert.Equal(HttpStatusCode.Unauthorized, await Try("secret-typed-as-name", "x"));
            for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, await Try("admin", "guess-" + i));
            Assert.Equal(HttpStatusCode.Unauthorized, await Try("admin", Password)); // blocked: even the right password is refused
            await using (var db = PostgresFixture.Context(cs))
            {
                var log = await db.AuditLog.Where(a => a.Action.StartsWith("signin.")).OrderBy(a => a.Id).ToListAsync();
                var unknown = log.First(a => a.Action == "signin.failed");
                Assert.Equal("(unknown user)", unknown.Actor);
                Assert.StartsWith("No account with the typed name", unknown.Details);
                Assert.DoesNotContain("secret-typed-as-name", string.Join(" ", log.Select(a => a.Details + a.Actor + a.EntityId)));
                var last = log.Last(a => a.Action == "signin.failed");
                Assert.Equal("admin", last.Actor);
                Assert.Contains("Wrong password. Failure 5 of 5 for this account and 6 of 20 from this network", last.Details);
                var blocked = Assert.Single(log, a => a.Action == "signin.blocked");
                Assert.Contains("blocked for 15 minutes (block 1 of 5", blocked.Details);
            }

            // the administrator sees the block and lifts it
            var audit = await admin.GetStringAsync("/admin/audit");
            Assert.Contains("Blocked from signing in", audit);
            var network = Regex.Match(audit, "name=\"network\" value=\"([^\"]+)\"").Groups[1].Value;
            Assert.Equal(HttpStatusCode.Redirect, (await admin.PostAsync("/admin/audit/unblock", Form(("__RequestVerificationToken", adminToken), ("network", network)))).StatusCode);
            Assert.DoesNotContain("Blocked from signing in", await admin.GetStringAsync("/admin/audit"));
            Assert.Equal(HttpStatusCode.Redirect, await Try("admin", Password));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOMEPAGE_ConnectionStrings__Default", null);
            Environment.SetEnvironmentVariable("HOMEPAGE_Paths__Data", null);
        }
    }

    private static string Token(string html) =>
        Regex.Match(html, "name=\"(?:__RequestVerificationToken|csrf-token)\" (?:value|content)=\"([^\"]+)\"").Groups[1].Value is { Length: > 0 } t
            ? t : throw new InvalidOperationException("No antiforgery token in the page.");

    private static FormUrlEncodedContent Form(params (string, string)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
}
