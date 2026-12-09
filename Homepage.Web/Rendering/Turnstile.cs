using System.Net;
using System.Text.Json;
using Homepage.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Homepage.Web.Rendering;

/// <summary>
/// Cloudflare Turnstile: the widget in public forms, the newsletter sign-up and the admin sign-in, and the check of its
/// answer with Cloudflare (siteverify). Each answer is good once and for 5 minutes, and only for the place it was made
/// for (its action).
/// </summary>
public sealed class Turnstile(IOptionsMonitor<TurnstileOptions> options, IHttpClientFactory http, ILogger<Turnstile> logger)
{
    public const string HttpClientName = "turnstile";
    /// <summary>The field the widget adds to its form.</summary>
    public const string ResponseField = "cf-turnstile-response";
    public const string Origin = "https://challenges.cloudflare.com";
    public const string ScriptUrl = Origin + "/turnstile/v0/api.js";
    private const string VerifyUrl = Origin + "/turnstile/v0/siteverify";

    public enum Place { Form, Subscribe, SignIn }

    public enum Result { Ok, Missing, Failed, Unavailable }

    public string SiteKey => options.CurrentValue.SiteKey.Trim();

    /// <summary>The widget's data-appearance: hidden until Cloudflare needs the visitor, unless set to always.</summary>
    public string Appearance => options.CurrentValue.Appearance.Trim().ToLowerInvariant() == "always" ? "always" : "interaction-only";

    /// <summary>Whether Turnstile is anywhere (for the Content-Security-Policy).</summary>
    public bool Configured => options.CurrentValue.Configured;

    public bool On(Place place)
    {
        var o = options.CurrentValue;
        return o.Configured && place switch { Place.Form => o.Forms, Place.Subscribe => o.Subscribe, _ => o.SignIn };
    }

    public static string Action(Place place) => place switch { Place.Form => "form", Place.Subscribe => "subscribe", _ => "signin" };

    /// <summary>Checks the widget's answer with Cloudflare. Ok when Turnstile is off for this place.</summary>
    public async Task<Result> VerifyAsync(Place place, string? token, IPAddress? ip, CancellationToken ct = default)
    {
        if (!On(place)) return Result.Ok;
        token = token?.Trim();
        if (string.IsNullOrEmpty(token) || token.Length > 2048) return Result.Missing;
        var fields = new Dictionary<string, string> { ["secret"] = options.CurrentValue.SecretKey.Trim(), ["response"] = token };
        if (ip is not null) fields["remoteip"] = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await http.CreateClient(HttpClientName).PostAsync(VerifyUrl, new FormUrlEncodedContent(fields), cts.Token);
            if (!res.IsSuccessStatusCode) { logger.LogWarning("Turnstile siteverify answered {Status}", (int)res.StatusCode); return Result.Unavailable; }
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;
            var success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            // The test keys answer without an action; real answers must be for this place, so one from elsewhere cannot be reused.
            var actionOk = !root.TryGetProperty("action", out var a) || a.ValueKind != JsonValueKind.String || a.GetString() is "" || a.GetString() == Action(place);
            if (!success && root.TryGetProperty("error-codes", out var codes) && codes.ValueKind == JsonValueKind.Array
                && codes.EnumerateArray().Any(c => c.GetString() is "invalid-input-secret" or "missing-input-secret"))
            {
                logger.LogError("Turnstile: Cloudflare does not accept the secret key (Turnstile:SecretKey)");
                return Result.Unavailable;
            }
            return success && actionOk ? Result.Ok : Result.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning(ex, "Turnstile siteverify could not be reached");
            return Result.Unavailable;
        }
    }

    /// <summary>What a visitor is told when the check did not pass.</summary>
    public static string Message(Result r) => r switch
    {
        Result.Missing => "The security check had not finished yet. Please send it again.",
        Result.Unavailable => "The security check could not be done right now. Please try again in a minute.",
        _ => "The security check did not pass. Please try again.",
    };
}
