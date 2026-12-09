using System.Net;
using System.Text.RegularExpressions;
using Homepage.Accounts;
using Homepage.Options;
using Homepage.Web;
using Homepage.Web.Rendering;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Homepage.Tests;

/// <summary>Stands in for Cloudflare's siteverify. The answer token decides: "ok:&lt;action&gt;", "ok", "down", anything else fails.</summary>
public sealed class FakeSiteverify : HttpMessageHandler
{
    public List<Dictionary<string, string>> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = (await request.Content!.ReadAsStringAsync(ct)).Split('&').Select(p => p.Split('='))
            .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p.ElementAtOrDefault(1) ?? ""));
        Calls.Add(form);
        var token = form.GetValueOrDefault("response") ?? "";
        if (token == "down") return new HttpResponseMessage(HttpStatusCode.BadGateway);
        if (form.GetValueOrDefault("secret") != "test-secret")
            return Json("""{"success":false,"error-codes":["invalid-input-secret"]}""");
        if (token == "ok") return Json("""{"success":true}""");
        if (token.StartsWith("ok:", StringComparison.Ordinal)) return Json($$"""{"success":true,"action":"{{token[3..]}}"}""");
        return Json("""{"success":false,"error-codes":["invalid-input-response"]}""");
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
}

public class TurnstileUnitTests
{
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static Turnstile Make(FakeSiteverify fake, string secret = "test-secret", bool forms = true) =>
        new(new FixedOptions<TurnstileOptions>(new TurnstileOptions { SiteKey = "site", SecretKey = secret, Forms = forms }), new Factory(fake),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Turnstile>.Instance);

    [Fact]
    public async Task AnswersAreCheckedWithCloudflare()
    {
        var fake = new FakeSiteverify();
        var t = Make(fake);
        var ip = IPAddress.Parse("203.0.113.8");
        Assert.Equal(Turnstile.Result.Ok, await t.VerifyAsync(Turnstile.Place.Form, "ok:form", ip));
        Assert.Equal("203.0.113.8", fake.Calls[0]["remoteip"]);
        Assert.Equal(Turnstile.Result.Ok, await t.VerifyAsync(Turnstile.Place.SignIn, "ok", ip));                // the test keys send no action
        Assert.Equal(Turnstile.Result.Failed, await t.VerifyAsync(Turnstile.Place.SignIn, "ok:form", ip));        // an answer from another place
        Assert.Equal(Turnstile.Result.Failed, await t.VerifyAsync(Turnstile.Place.Form, "made-up", ip));
        Assert.Equal(Turnstile.Result.Missing, await t.VerifyAsync(Turnstile.Place.Form, "", ip));
        Assert.Equal(Turnstile.Result.Missing, await t.VerifyAsync(Turnstile.Place.Form, new string('x', 3000), ip));
        Assert.Equal(Turnstile.Result.Unavailable, await t.VerifyAsync(Turnstile.Place.Form, "down", ip));
        Assert.Equal(Turnstile.Result.Unavailable, await Make(fake, secret: "wrong").VerifyAsync(Turnstile.Place.Form, "ok", ip)); // our mistake, not the visitor's
        var calls = fake.Calls.Count;
        Assert.Equal(Turnstile.Result.Ok, await Make(fake, forms: false).VerifyAsync(Turnstile.Place.Form, "", ip)); // off for forms: nothing to check
        Assert.Equal(calls, fake.Calls.Count);
        Assert.False(Make(fake, forms: false).On(Turnstile.Place.Form));
        Assert.True(Make(fake, forms: false).On(Turnstile.Place.Subscribe));
    }

    [Fact]
    public void ContentSecurityPolicyAllowsTurnstileOnlyWhenUsed()
    {
        Assert.Equal(WebExtensions.PublicCsp, WebExtensions.WithTurnstile(WebExtensions.PublicCsp, false));
        var pub = WebExtensions.WithTurnstile(WebExtensions.PublicCsp, true);
        Assert.Contains("script-src 'self' https://challenges.cloudflare.com;", pub);
        Assert.Contains("frame-src https://challenges.cloudflare.com https://www.youtube-nocookie.com", pub);
        var admin = WebExtensions.WithTurnstile(WebExtensions.AdminCsp, true);
        Assert.Contains("script-src 'self' https://challenges.cloudflare.com 'unsafe-eval'", admin);
        Assert.Contains("frame-src https://challenges.cloudflare.com; frame-ancestors 'self'", admin);
    }

    [Fact]
    public void FormsAndSignUpsAreLimited()
    {
        var time = new ShiftedTime(TimeSpan.Zero);
        var limits = new SubmitLimiter(time);
        var ip = IPAddress.Parse("203.0.113.30");
        for (var i = 0; i < SubmitLimiter.PerTenMinutes; i++) Assert.True(limits.TryForm(1, ip));
        Assert.False(limits.TryForm(1, ip));                              // 3 in 10 minutes
        Assert.True(limits.TryForm(2, ip));                               // another form counts apart
        Assert.True(limits.TryForm(1, IPAddress.Parse("198.51.100.1"))); // another network too
        for (var day = 0; day < 3; day++)
        {
            time.By += TimeSpan.FromMinutes(11);
            for (var i = 0; i < SubmitLimiter.PerTenMinutes && limits.TryForm(1, ip); i++) { }
        }
        time.By += TimeSpan.FromMinutes(11);
        Assert.False(limits.TryForm(1, ip));                              // 10 a day
        time.By += TimeSpan.FromDays(1);
        Assert.True(limits.TryForm(1, ip));

        // sign-ups: per address, whatever the network (no flood of confirmation emails)
        for (var i = 0; i < SubmitLimiter.PerAddressPerDay; i++) Assert.True(limits.TrySubscribe(5, "Victim@Example.com", IPAddress.Parse($"198.51.100.{10 + i}")));
        Assert.False(limits.TrySubscribe(5, "victim@example.com", IPAddress.Parse("198.51.100.99")));
        Assert.True(limits.TrySubscribe(5, "someone@example.com", IPAddress.Parse("198.51.100.99")));
    }
}

/// <summary>Over HTTP with Turnstile configured: forms, sign-ups and sign-in need the check.</summary>
[Collection("Postgres"), Trait("Category", "Postgres")]
public sealed class TurnstileHttpTests(PostgresFixture pg)
{
    private const string Password = "test-password-123";

    [Fact]
    public async Task FormsSignUpsAndSignInNeedTheCheck()
    {
        var cs = await pg.CreateDatabaseAsync();
        var data = Directory.CreateTempSubdirectory("homepage-test-").FullName;
        Environment.SetEnvironmentVariable("HOMEPAGE_ConnectionStrings__Default", cs);
        Environment.SetEnvironmentVariable("HOMEPAGE_Paths__Data", data);
        Environment.SetEnvironmentVariable("HOMEPAGE_Turnstile__SiteKey", "test-site-key");
        Environment.SetEnvironmentVariable("HOMEPAGE_Turnstile__SecretKey", "test-secret");
        try
        {
            var fake = new FakeSiteverify();
            await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseEnvironment("Testing")
                .ConfigureTestServices(s => s.AddHttpClient(Turnstile.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => fake)));
            using (var scope = app.Services.CreateScope())
                Assert.True((await scope.ServiceProvider.GetRequiredService<AccountService>().CreateAsync("admin", "Admin", Password, "test", makeAdmin: true)).Result.Ok);
            var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

            // sign-in: the widget is on the page, and the CSP lets it load
            var login = await client.GetAsync("/admin/login");
            var loginHtml = await login.Content.ReadAsStringAsync();
            Assert.Contains("class=\"hp-turnstile cf-turnstile\" data-sitekey=\"test-site-key\" data-action=\"signin\"", loginHtml);
            // unseen unless Cloudflare wants a click, and started only when someone uses the form
            Assert.Contains("data-appearance=\"interaction-only\" data-execution=\"execute\"", loginHtml);
            Assert.Contains("/js/turnstile-wait.js", loginHtml);
            Assert.Contains("src=\"https://challenges.cloudflare.com/turnstile/v0/api.js\"", loginHtml);
            Assert.Contains("https://challenges.cloudflare.com", login.Headers.GetValues("Content-Security-Policy").Single());
            var token = Token(loginHtml);
            async Task<HttpResponseMessage> SignIn(string? check)
            {
                var f = new List<(string, string)> { ("__RequestVerificationToken", token), ("userName", "admin"), ("password", Password) };
                if (check is not null) f.Add((Turnstile.ResponseField, check));
                return await client.PostAsync("/admin/login", Form([.. f]));
            }
            var noCheck = await SignIn(null);
            Assert.Equal(HttpStatusCode.Unauthorized, noCheck.StatusCode);
            Assert.Contains("security check", await noCheck.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, (await SignIn("ok:form")).StatusCode);    // an answer made for a form
            Assert.Equal(HttpStatusCode.Redirect, (await SignIn("ok:signin")).StatusCode);
            token = Token(await client.GetStringAsync("/admin"));

            // a form and a list, on a page
            var res = await client.PostAsync("/admin/mail/lists", Form(("__RequestVerificationToken", token), ("name", "News"), ("description", ""), ("doubleOptIn", "true")));
            var listId = res.Headers.Location!.ToString().Split('/').Last();
            res = await client.PostAsync("/admin/forms", Form(("__RequestVerificationToken", token), ("name", "Contact"), ("enabled", "true"), ("submitLabel", "Send"),
                ("successMessage", "Thanks!"), ("fields", """[{"label":"Email","type":"Email","required":true}]""")));
            var formId = res.Headers.Location!.ToString().Split('/').Last();
            var dash = await client.GetStringAsync("/admin");
            var gm = Regex.Match(dash, "name=\"groupId\"(?:\\s+value=\"(\\d+)\"|>\\s*<option value=\"(\\d+)\")");
            res = await client.PostAsync("/admin/content/new", Form(("__RequestVerificationToken", token), ("title", "Contact"), ("type", "page"),
                ("groupId", gm.Groups[1].Success ? gm.Groups[1].Value : gm.Groups[2].Value)));
            var pageId = res.Headers.Location!.ToString().Split('-').Last();
            foreach (var (type, prop, value) in new[] { ("subscribe", "p.ListId", listId), ("form", "p.FormId", formId) })
            {
                var ins = new HttpRequestMessage(HttpMethod.Post, $"/admin/editor/content-{pageId}/ops")
                { Content = new StringContent($$"""{"op":"insert","type":"{{type}}","parentId":null,"index":0}""", System.Text.Encoding.UTF8, "application/json") };
                ins.Headers.Add("RequestVerificationToken", token);
                ins.Headers.Add("Accept", "application/json");
                var blockId = Regex.Match(await (await client.SendAsync(ins)).Content.ReadAsStringAsync(), "\"newId\":\"([^\"]+)\"").Groups[1].Value;
                var props = new HttpRequestMessage(HttpMethod.Post, $"/admin/editor/content-{pageId}/props/{blockId}") { Content = Form((prop, value)) };
                props.Headers.Add("RequestVerificationToken", token);
                props.Headers.Add("HX-Request", "true");
                Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(props)).StatusCode);
            }
            Assert.Contains("Security check (Cloudflare Turnstile) appears here", await client.GetStringAsync($"/admin/editor/content-{pageId}/canvas"));
            await client.PostAsync($"/admin/content/{pageId}/publish", Form(("__RequestVerificationToken", token)));
            var page = await client.GetAsync("/contact");
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("data-action=\"form\"", html);
            Assert.Contains("data-action=\"subscribe\"", html);
            Assert.Contains("https://challenges.cloudflare.com", page.Headers.GetValues("Content-Security-Policy").Single());

            // visitors
            var visitor = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var guard = new FormGuard(app.Services.GetRequiredService<IDataProtectionProvider>(), new ShiftedTime(TimeSpan.FromMinutes(-1)));
            async Task<HttpResponseMessage> Send(string url, string scope, string? check, params (string, string)[] f)
            {
                var fields = new List<(string, string)> { (FormGuard.TokenField, guard.Issue(scope)), (FormGuard.TrapField, "") };
                fields.AddRange(f);
                if (check is not null) fields.Add((Turnstile.ResponseField, check));
                var r = new HttpRequestMessage(HttpMethod.Post, url) { Content = Form([.. fields]) };
                r.Headers.Add("Accept", "application/json");
                return await visitor.SendAsync(r);
            }
            // (every /hp/forms and /hp/mail request also counts toward 10 a minute per network: this test stays under that)
            var formUrl = $"/hp/forms/{formId}";
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(formUrl, "form:" + formId, null, ("email", "a@example.com"))).StatusCode);
            var calls = fake.Calls.Count;
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(formUrl, "form:" + formId, "ok:form", ("email", "not-an-address"))).StatusCode);
            Assert.Equal(calls, fake.Calls.Count); // mistakes in the answers do not use up the check
            for (var i = 0; i < SubmitLimiter.PerTenMinutes; i++)
                Assert.Equal(HttpStatusCode.OK, (await Send(formUrl, "form:" + formId, "ok:form", ("email", $"p{i}@example.com"))).StatusCode);
            Assert.Equal((HttpStatusCode)429, (await Send(formUrl, "form:" + formId, "ok:form", ("email", "p9@example.com"))).StatusCode);

            var subUrl = $"/hp/mail/subscribe/{listId}";
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(subUrl, "list:" + listId, null, ("email", "s@example.com"))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Send(subUrl, "list:" + listId, "ok:form", ("email", "s@example.com"))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send(subUrl, "list:" + listId, "ok:subscribe", ("email", "s@example.com"))).StatusCode);
        }
        finally
        {
            foreach (var v in new[] { "HOMEPAGE_ConnectionStrings__Default", "HOMEPAGE_Paths__Data", "HOMEPAGE_Turnstile__SiteKey", "HOMEPAGE_Turnstile__SecretKey" })
                Environment.SetEnvironmentVariable(v, null);
        }
    }

    private static string Token(string html) =>
        Regex.Match(html, "name=\"(?:__RequestVerificationToken|csrf-token)\" (?:value|content)=\"([^\"]+)\"").Groups[1].Value is { Length: > 0 } t
            ? t : throw new InvalidOperationException("No antiforgery token in the page.");

    private static FormUrlEncodedContent Form(params (string, string)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2)));
}
