using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ─────────────────────────────────────────────────────────────────────────────
// 1. YARP — Reverse Proxy
//    Lee la configuración de rutas y clusters desde appsettings.json
// ─────────────────────────────────────────────────────────────────────────────
builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

// ─────────────────────────────────────────────────────────────────────────────
// 2. AUTENTICACIÓN JWT CENTRALIZADA (HMAC-SHA256 + Dual-Key Zero-Downtime)
//    El Gateway valida el JWT emitido por Lani.Services.Identity.
//    Las peticiones válidas se reenvían a la red privada downstream;
//    las inválidas son rechazadas aquí en la frontera pública con 401.
// ─────────────────────────────────────────────────────────────────────────────
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme    = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        var jwtKey = builder.Configuration["Jwt:Key"]
            ?? throw new InvalidOperationException("Falta la configuración Jwt:Key en el Gateway.");
        var jwtPreviousKey = builder.Configuration["Jwt:PreviousKey"];
        var issuer = builder.Configuration["Jwt:Issuer"] ?? "Lani.Identity";
        var audience = builder.Configuration["Jwt:Audience"] ?? "Lani.Apps";

        var signingKeys = new List<SecurityKey>
        {
            new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(jwtKey))
        };
        if (!string.IsNullOrWhiteSpace(jwtPreviousKey))
        {
            signingKeys.Add(new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(jwtPreviousKey)));
        }

        options.RequireHttpsMetadata = false; // Red interna Railway (TLS termina en borde)
        options.SaveToken            = false;
        options.IncludeErrorDetails  = builder.Environment.IsDevelopment();

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer           = true,
            ValidIssuer              = issuer,
            ValidateAudience         = true,
            ValidAudience            = audience,
            ValidateLifetime         = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys        = signingKeys,
            ClockSkew                = TimeSpan.FromSeconds(30),
            RoleClaimType            = "role" // Compatible con [Authorize(Roles = "...")]
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                var isAnonymousEndpoint = ctx.HttpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() != null;
                var path = ctx.Request.Path.Value ?? string.Empty;
                var isPublicDownstreamAuthPath =
                    path.StartsWith("/.well-known/", StringComparison.OrdinalIgnoreCase) ||
                    (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
                     (path.Contains("/auth/", StringComparison.OrdinalIgnoreCase) ||
                      path.Contains("/onboarding/", StringComparison.OrdinalIgnoreCase) ||
                      path.Contains("/catalog/", StringComparison.OrdinalIgnoreCase) ||
                      path.Contains("/exchange-rates/", StringComparison.OrdinalIgnoreCase) ||
                      path.Contains("/businesses/by-acronym/", StringComparison.OrdinalIgnoreCase) ||
                      path.Contains("/businesses/onboarding-capabilities", StringComparison.OrdinalIgnoreCase)));

                if (isAnonymousEndpoint || isPublicDownstreamAuthPath)
                {
                    ctx.NoResult();
                }

                return Task.CompletedTask;
            },
            OnAuthenticationFailed = ctx =>
            {
                var logger = ctx.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Lani.API.Gateway.Auth");
                logger.LogWarning(
                    "[Gateway Auth Failed] Ruta {Path} - {ExceptionType}: {Message}",
                    ctx.Request.Path,
                    ctx.Exception.GetType().Name,
                    ctx.Exception.Message);

                if (!ctx.Response.HasStarted)
                {
                    // No exponer mensajes internos de excepción en producción (OWASP API8)
                    ctx.Response.Headers["WWW-Authenticate"] = "Bearer error=\"invalid_token\"";
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

// ─────────────────────────────────────────────────────────────────────────────
// 2.5 RATE LIMITING EN FRONTERA (Anti fuerza bruta / OTP abuse)
// ─────────────────────────────────────────────────────────────────────────────
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        await context.HttpContext.Response.WriteAsync(
            "{\"status\":429,\"message\":\"Demasiadas solicitudes. Intenta de nuevo en unos segundos.\"}",
            cancellationToken);
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        var path = httpContext.Request.Path.Value ?? string.Empty;
        if (path.Equals("/health", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetNoLimiter("health");

        var forwarded = httpContext.Request.Headers["X-Forwarded-For"].FirstOrDefault();
        var clientIp = !string.IsNullOrWhiteSpace(forwarded)
            ? forwarded.Split(',')[0].Trim()
            : (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");

        var isSensitiveAuth =
            path.Contains("/auth/", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/verify-otp", StringComparison.OrdinalIgnoreCase);

        if (isSensitiveAuth)
        {
            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"auth:{clientIp}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0
                });
        }

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"api:{clientIp}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 180,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 10
            });
    });
});

// ─────────────────────────────────────────────────────────────────────────────
// 3. CORS
//    Restrictivo en Producción por defecto; configurable vía Cors__AllowedOrigins__*
// ─────────────────────────────────────────────────────────────────────────────
var defaultOrigins = builder.Environment.IsDevelopment()
    ? new[] { "*" }
    : new[] { "https://lani.app", "https://app.lani.app", "https://admin.lani.app", "https://lani360.com" };

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? defaultOrigins;

builder.Services.AddCors(options =>
{
    options.AddPolicy("LaniGatewayCors", policy =>
    {
        if (allowedOrigins.Contains("*"))
        {
            policy.AllowAnyOrigin()
                  .AllowAnyMethod()
                  .AllowAnyHeader();
        }
        else
        {
            policy.WithOrigins(allowedOrigins)
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .AllowCredentials();
        }
    });
});

// ─────────────────────────────────────────────────────────────────────────────
// 4. HEALTH CHECK
// ─────────────────────────────────────────────────────────────────────────────
builder.Services.AddHealthChecks();

// ─────────────────────────────────────────────────────────────────────────────
// PIPELINE
// ─────────────────────────────────────────────────────────────────────────────
var app = builder.Build();

// Cabeceras de seguridad HTTP en todas las respuestas
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
        if (!app.Environment.IsDevelopment())
        {
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        }
        headers.Remove("Server");
        headers.Remove("X-Powered-By");
        return Task.CompletedTask;
    });
    await next();
});

// Health probe Railway
app.MapHealthChecks("/health");

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseCors("LaniGatewayCors");
app.UseRateLimiter();

// Autenticación y Autorización en frontera
app.UseAuthentication();
app.UseAuthorization();

// Ruteo dinámico YARP hacia *.railway.internal
app.MapReverseProxy();

app.Run();
