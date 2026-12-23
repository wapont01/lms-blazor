using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Lms.Application.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Lms.Web.Services;

public static class MetaSignIn
{
    private const string FacebookScheme = "Facebook";
    private const string FacebookIssuer = "https://www.facebook.com";
    private const string InstagramIssuer = "https://www.instagram.com";
    private const string InstagramStateCookie = "Lms.Meta.Instagram.State";
    private const string PendingCookie = "Lms.Meta.Pending";

    public static void AddMetaSignIn(this WebApplicationBuilder builder)
    {
        builder.Services.AddScoped<IFederatedAccountService, FederatedAccountService>();
        AddFacebook(builder);
    }

    private static void AddFacebook(WebApplicationBuilder builder)
    {
        if (!builder.Configuration.GetValue<bool>("Authentication:Facebook:Enabled")) return;
        var clientId = builder.Configuration["Authentication:Facebook:ClientId"];
        var secret = builder.Configuration["Authentication:Facebook:ClientSecret"];
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Facebook sign-in requires a Meta App ID and App Secret.");

        builder.Services.AddAuthentication().AddOAuth(FacebookScheme, options =>
        {
            options.ClientId = clientId;
            options.ClientSecret = secret;
            options.CallbackPath = "/signin-facebook";
            options.AuthorizationEndpoint = "https://www.facebook.com/v26.0/dialog/oauth";
            options.TokenEndpoint = "https://graph.facebook.com/v26.0/oauth/access_token";
            options.UserInformationEndpoint = "https://graph.facebook.com/v26.0/me?fields=id,name,email";
            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.SaveTokens = false;
            options.UsePkce = true;
            options.Scope.Add("email");
            options.Scope.Add("public_profile");
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            options.CorrelationCookie.SecurePolicy = builder.Environment.IsDevelopment()
                ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.Events.OnCreatingTicket = async context =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, options.UserInformationEndpoint);
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", context.AccessToken);
                using var response = await context.Backchannel.SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, context.HttpContext.RequestAborted);
                response.EnsureSuccessStatusCode();
                using var user = JsonDocument.Parse(
                    await response.Content.ReadAsStreamAsync(context.HttpContext.RequestAborted));
                var root = user.RootElement;
                var subject = root.TryGetProperty("id", out var id) ? id.GetString() : null;
                var email = root.TryGetProperty("email", out var address) ? address.GetString() : null;
                var name = root.TryGetProperty("name", out var display) ? display.GetString() : null;
                if (string.IsNullOrWhiteSpace(subject))
                {
                    context.Fail("Facebook did not return an identity.");
                    return;
                }
                var claims = new List<Claim> { new("sub", subject) };
                if (!string.IsNullOrWhiteSpace(email)) claims.Add(new("email", email));
                if (!string.IsNullOrWhiteSpace(name)) claims.Add(new("name", name));
                context.Identity!.AddClaims(claims);
            };
            options.Events.OnTicketReceived = async context =>
            {
                var principal = await CompleteOrRedirectForEmailAsync(context.HttpContext,
                    context.Properties!, FacebookIssuer,
                    context.Principal?.FindFirstValue("sub") ?? "",
                    context.Principal?.FindFirstValue("email"),
                    context.Principal?.FindFirstValue("name"), FacebookScheme);
                if (principal is null)
                    context.HandleResponse();
                else
                    context.Principal = principal;
            };
            options.Events.OnRemoteFailure = context =>
                RedirectAuthenticationFailure(context, FacebookScheme);
        });
    }

    public static void MapMetaSignIn(this WebApplication app)
    {
        if (app.Configuration.GetValue<bool>("Authentication:Facebook:Enabled"))
            MapChallenge(app, "/auth/facebook/login", FacebookScheme);
        if (app.Configuration.GetValue<bool>("Authentication:Instagram:Enabled"))
        {
            app.MapGet("/auth/instagram/login", StartInstagramAsync)
                .RequireRateLimiting("login");
            app.MapGet("/auth/instagram/callback", CompleteInstagramAsync)
                .RequireRateLimiting("login");
        }
        MapSocialEmailOnboarding(app);
    }

    private static void MapChallenge(WebApplication app, string path, string scheme)
    {
        app.MapGet(path, (HttpContext context, string? returnUrl) =>
        {
            var safe = SafeReturnUrl(returnUrl);
            return TypedResults.Challenge(new AuthenticationProperties { RedirectUri = safe }, [scheme]);
        }).RequireRateLimiting("login").WithSummary($"Start {scheme} sign-in.");
    }

    private static async Task<IResult> StartInstagramAsync(
        HttpContext context, IConfiguration configuration, IDataProtectionProvider protection,
        string? returnUrl)
    {
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var payload = new InstagramState(state, SafeReturnUrl(returnUrl), DateTimeOffset.UtcNow.AddMinutes(15));
        AppendProtectedCookie(context, protection, InstagramStateCookie, payload,
            TimeSpan.FromMinutes(15));
        var clientId = configuration["Authentication:Instagram:ClientId"];
        var callback = InstagramCallback(context);
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(
            configuration["Authentication:Instagram:ClientSecret"]))
            return TypedResults.LocalRedirect("/login?error=instagram");
        var query = QueryHelpers.AddQueryString("https://www.instagram.com/oauth/authorize",
            new Dictionary<string, string?>
            {
                ["client_id"] = clientId,
                ["redirect_uri"] = callback,
                ["response_type"] = "code",
                ["scope"] = "instagram_business_basic",
                ["state"] = state,
                ["enable_fb_login"] = "true"
            });
        return await Task.FromResult(TypedResults.Redirect(query));
    }

    private static async Task<IResult> CompleteInstagramAsync(
        HttpContext context, IConfiguration configuration, IDataProtectionProvider protection,
        IHttpClientFactory clients, string? code, string? state, string? error)
    {
        var pendingState = ReadProtectedCookie<InstagramState>(
            context, protection, InstagramStateCookie);
        context.Response.Cookies.Delete(InstagramStateCookie);
        if (pendingState is null || pendingState.ExpiresAtUtc <= DateTimeOffset.UtcNow
            || !FixedTimeEquals(pendingState.State, state) || string.IsNullOrWhiteSpace(code))
            return TypedResults.LocalRedirect("/login?error=instagram");

        var clientId = configuration["Authentication:Instagram:ClientId"];
        var secret = configuration["Authentication:Instagram:ClientSecret"];
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret))
            return TypedResults.LocalRedirect("/login?error=instagram");
        try
        {
            var client = clients.CreateClient("Instagram");
            using var tokenRequest = new HttpRequestMessage(HttpMethod.Post,
                "https://api.instagram.com/oauth/access_token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = clientId,
                    ["client_secret"] = secret,
                    ["grant_type"] = "authorization_code",
                    ["redirect_uri"] = InstagramCallback(context),
                    ["code"] = code
                })
            };
            using var tokenResponse = await client.SendAsync(tokenRequest, context.RequestAborted);
            tokenResponse.EnsureSuccessStatusCode();
            using var tokenDocument = JsonDocument.Parse(
                await tokenResponse.Content.ReadAsStreamAsync(context.RequestAborted));
            var token = tokenDocument.RootElement.GetProperty("data")[0];
            var accessToken = token.GetProperty("access_token").GetString()
                ?? throw new InvalidDataException("Instagram did not return an access token.");
            var subject = token.GetProperty("user_id").GetRawText().Trim('"');
            var profileUri = QueryHelpers.AddQueryString("https://graph.instagram.com/me",
                new Dictionary<string, string?>
                {
                    ["fields"] = "id,username,account_type",
                    ["access_token"] = accessToken
                });
            using var profileResponse = await client.GetAsync(profileUri, context.RequestAborted);
            profileResponse.EnsureSuccessStatusCode();
            using var profileDocument = JsonDocument.Parse(
                await profileResponse.Content.ReadAsStreamAsync(context.RequestAborted));
            var username = profileDocument.RootElement.TryGetProperty("username", out var value)
                ? value.GetString() : null;
            SetPendingEmail(context, protection, new PendingMetaIdentity(
                InstagramIssuer, subject, username, pendingState.ReturnUrl,
                null, null, DateTimeOffset.UtcNow.AddMinutes(15), 0));
            return TypedResults.LocalRedirect("/social-email");
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException
            or JsonException or KeyNotFoundException or IndexOutOfRangeException)
        {
            context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MetaSignIn")
                .LogWarning(exception, "Instagram sign-in could not be completed.");
            return TypedResults.LocalRedirect("/login?error=instagram");
        }
    }

    private static void MapSocialEmailOnboarding(WebApplication app)
    {
        app.MapPost("/auth/social/email", async Task<IResult> (
            HttpContext context, [FromForm] SocialEmailRequest form, IDataProtectionProvider protection,
            IEmailService email, CancellationToken ct) =>
        {
            var pending = ReadProtectedCookie<PendingMetaIdentity>(context, protection, PendingCookie);
            var normalized = form.Email?.Trim().ToLowerInvariant();
            if (pending is null || pending.ExpiresAtUtc <= DateTimeOffset.UtcNow
                || string.IsNullOrWhiteSpace(normalized) || normalized.Length > 160
                || !MailAddress.TryCreate(normalized, out var parsed) || parsed.Address != normalized)
                return TypedResults.LocalRedirect("/social-email?error=expired");
            var code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString("D6");
            pending = pending with
            {
                Email = normalized,
                CodeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))),
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(10),
                Attempts = 0
            };
            var sent = await email.SendAsync(new EmailMessage(normalized,
                "Verify your LMS sign-in email",
                $"<p>Your LMS sign-in code is <strong>{code}</strong>.</p><p>This code expires in 10 minutes.</p>"));
            if (!sent) return TypedResults.LocalRedirect("/social-email?error=delivery");
            AppendProtectedCookie(context, protection, PendingCookie, pending, TimeSpan.FromMinutes(10));
            return TypedResults.LocalRedirect("/social-email?step=code");
        }).RequireRateLimiting("login").DisableAntiforgery();

        app.MapPost("/auth/social/code", async Task<IResult> (
            HttpContext context, [FromForm] SocialEmailCodeRequest form,
            IDataProtectionProvider protection, IFederatedAccountService accounts,
            IAuditLogService audit, CancellationToken ct) =>
        {
            var pending = ReadProtectedCookie<PendingMetaIdentity>(context, protection, PendingCookie);
            if (pending is null || pending.ExpiresAtUtc <= DateTimeOffset.UtcNow
                || pending.Email is null || pending.CodeHash is null)
                return TypedResults.LocalRedirect("/social-email?error=expired");
            var codeHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(form.Code?.Trim() ?? "")));
            if (!FixedTimeEquals(pending.CodeHash, codeHash))
            {
                pending = pending with { Attempts = pending.Attempts + 1 };
                if (pending.Attempts >= 5)
                {
                    context.Response.Cookies.Delete(PendingCookie);
                    return TypedResults.LocalRedirect("/social-email?error=attempts");
                }
                AppendProtectedCookie(context, protection, PendingCookie, pending,
                    pending.ExpiresAtUtc - DateTimeOffset.UtcNow);
                return TypedResults.LocalRedirect("/social-email?step=code&error=code");
            }
            try
            {
                var user = await accounts.ResolveAsync(pending.Issuer, pending.Subject,
                    pending.Email, pending.Name, ct, emailVerified: true);
                context.Response.Cookies.Delete(PendingCookie);
                return await EmailJourneyEndpoints.SignInAsync(
                    context, user, pending.ReturnUrl, audit);
            }
            catch (FederatedSignInException)
            {
                context.Response.Cookies.Delete(PendingCookie);
                return TypedResults.LocalRedirect("/login?error=social-account");
            }
        }).RequireRateLimiting("login").DisableAntiforgery();
    }

    private static async Task<ClaimsPrincipal?> CompleteOrRedirectForEmailAsync(
        HttpContext context, AuthenticationProperties properties, string issuer,
        string subject, string? email, string? name, string scheme)
    {
        var safeUrl = SafeReturnUrl(properties.RedirectUri);
        if (string.IsNullOrWhiteSpace(email))
        {
            SetPendingEmail(context,
                context.RequestServices.GetRequiredService<IDataProtectionProvider>(),
                new PendingMetaIdentity(issuer, subject, name, safeUrl,
                    null, null, DateTimeOffset.UtcNow.AddMinutes(15), 0));
            context.Response.Redirect("/social-email");
            return null;
        }
        try
        {
            var user = await context.RequestServices.GetRequiredService<IFederatedAccountService>()
                .ResolveAsync(issuer, subject, email, name, context.RequestAborted);
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.DisplayName),
                new Claim(ClaimTypes.Email, user.Email),
                new Claim(ClaimTypes.Role, user.Role)
            };
            return new ClaimsPrincipal(new ClaimsIdentity(
                claims, FacebookScheme, ClaimTypes.Name, ClaimTypes.Role));
        }
        catch (FederatedSignInException)
        {
            context.Response.Redirect($"/login?error={scheme.ToLowerInvariant()}");
            return null;
        }
    }

    private static Task RedirectAuthenticationFailure(RemoteFailureContext context, string scheme)
    {
        context.HandleResponse();
        context.Response.Redirect($"/login?error={scheme.ToLowerInvariant()}");
        return Task.CompletedTask;
    }

    private static void SetPendingEmail(HttpContext context, IDataProtectionProvider protection,
        PendingMetaIdentity identity) =>
        AppendProtectedCookie(context, protection, PendingCookie, identity,
            TimeSpan.FromMinutes(15));

    private static void AppendProtectedCookie<T>(HttpContext context, IDataProtectionProvider protection,
        string name, T value, TimeSpan lifetime)
    {
        var encoded = protection.CreateProtector(name).Protect(JsonSerializer.Serialize(value));
        context.Response.Cookies.Append(name, encoded, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            MaxAge = lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromMinutes(1)
        });
    }

    private static T? ReadProtectedCookie<T>(HttpContext context, IDataProtectionProvider protection,
        string name) where T : class
    {
        if (!context.Request.Cookies.TryGetValue(name, out var value)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(
                protection.CreateProtector(name).Unprotect(value));
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }
    }

    private static bool FixedTimeEquals(string? expected, string? actual) =>
        expected is not null && actual is not null
        && expected.Length == actual.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));

    private static string SafeReturnUrl(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.StartsWith('/')
        && !value.StartsWith("//") && !value.Contains('\\') && !value.Any(char.IsControl)
            ? value : "/";

    private static string InstagramCallback(HttpContext context) =>
        $"{context.Request.Scheme}://{context.Request.Host}/auth/instagram/callback";

    public sealed record SocialEmailRequest(string? Email);
    public sealed record SocialEmailCodeRequest(string? Code);
    private sealed record InstagramState(string State, string ReturnUrl, DateTimeOffset ExpiresAtUtc);
    private sealed record PendingMetaIdentity(
        string Issuer, string Subject, string? Name, string ReturnUrl,
        string? Email, string? CodeHash, DateTimeOffset ExpiresAtUtc, int Attempts);
}
