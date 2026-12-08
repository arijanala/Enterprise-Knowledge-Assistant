using KnowledgeAssistant.Ui.Options;
using KnowledgeAssistant.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<UiOptions>(builder.Configuration.GetSection(UiOptions.SectionName));
var uiOptions = builder.Configuration.GetSection(UiOptions.SectionName).Get<UiOptions>() ?? new UiOptions();

builder.Services.AddRazorPages();
builder.Services.AddHttpContextAccessor();
var redisConfiguration = builder.Configuration["Cache:RedisConfiguration"];
if (!string.IsNullOrWhiteSpace(redisConfiguration))
{
    builder.Services.AddStackExchangeRedisCache(options => options.Configuration = redisConfiguration);
}
else if (builder.Environment.IsProduction())
{
    throw new InvalidOperationException("Cache:RedisConfiguration must be set in Production so UI sessions are shared and persistent.");
}
else
{
    builder.Services.AddDistributedMemoryCache();
}
// The browser receives an opaque session key; the ticket (and Keycloak tokens) stay server-side.
builder.Services.AddSingleton<ITicketStore, DistributedCacheTicketStore>();
builder.Services.AddScoped<TokenService>();
builder.Services.AddHttpClient<ApiClient>(client =>
{
    client.BaseAddress = new Uri(uiOptions.ApiBaseUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromMinutes(2);
});
builder.Services.AddHttpClient("oidc", client => client.Timeout = TimeSpan.FromSeconds(15));

var dataProtection = builder.Services.AddDataProtection().SetApplicationName("KnowledgeAssistant.Ui");
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    Directory.CreateDirectory(keysPath);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    options.DefaultSignOutScheme = OpenIdConnectDefaults.AuthenticationScheme;
})
.AddCookie(options =>
{
    options.Cookie.Name = "aegis-ui";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.AccessDeniedPath = "/Denied";
})
.AddOpenIdConnect(options =>
{
    options.Authority = uiOptions.Authority;
    options.MetadataAddress = string.IsNullOrWhiteSpace(uiOptions.MetadataAddress)
        ? uiOptions.Authority.TrimEnd('/') + "/.well-known/openid-configuration"
        : uiOptions.MetadataAddress;
    options.RequireHttpsMetadata = uiOptions.RequireHttpsMetadata;
    options.ClientId = uiOptions.ClientId;
    options.ClientSecret = null;
    options.ResponseType = OpenIdConnectResponseType.Code;
    options.UsePkce = true;
    options.SaveTokens = true;
    options.GetClaimsFromUserInfoEndpoint = true;
    options.CallbackPath = "/signin-oidc";
    options.SignedOutCallbackPath = "/signout-callback-oidc";
    options.SignedOutRedirectUri = "/SignedOut";
    // Keycloak posts the authorization response back cross-site, so the state/nonce cookies
    // must be sent on that POST.
    options.CorrelationCookie.SameSite = SameSiteMode.None;
    options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.Always;
    options.NonceCookie.SameSite = SameSiteMode.None;
    options.NonceCookie.SecurePolicy = CookieSecurePolicy.Always;
    options.MapInboundClaims = false;
    options.Scope.Clear();
    options.Scope.Add("openid");
    options.Scope.Add("profile");
    options.Scope.Add("email");
    options.TokenValidationParameters = new TokenValidationParameters
    {
        NameClaimType = "preferred_username",
        RoleClaimType = "roles"
    };
    options.Events = new OpenIdConnectEvents
    {
        OnRedirectToIdentityProviderForSignOut = context =>
        {
            var logger = context.HttpContext.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("KnowledgeAssistant.Ui.SignOut");
            logger.LogInformation("Starting Keycloak sign-out. ID token hint present: {HasIdTokenHint}",
                !string.IsNullOrWhiteSpace(context.ProtocolMessage.IdTokenHint));
            return Task.CompletedTask;
        },
        OnRemoteFailure = context =>
        {
            context.HandleResponse();
            context.Response.Redirect("/Error?reason=signin");
            return Task.CompletedTask;
        }
    };
});

builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
    .Configure<ITicketStore>((options, store) => options.SessionStore = store);

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error");
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    var keycloakOrigin = new Uri(uiOptions.Authority, UriKind.Absolute).GetLeftPart(UriPartial.Authority);
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; style-src 'self' 'unsafe-inline'; script-src 'self'; " +
        "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; " +
        $"base-uri 'self'; form-action 'self' {keycloakOrigin}";
    await next();
});

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" })).AllowAnonymous();

app.Run();

public partial class Program;
