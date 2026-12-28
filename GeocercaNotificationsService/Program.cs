using System.Reflection;
using System.Threading.RateLimiting;
using Dapper;
using GeocercaNotificationsService.Auth;
using GeocercaNotificationsService.Handlers;
using GeocercaNotificationsService.Hubs;
using GeocercaNotificationsService.Models;
using GeocercaNotificationsService.Repositories;
using GeocercaNotificationsService.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.OpenApi.Models;

// Permitir mapeo automático de columnas con guion bajo (snake_case a PascalCase en Dapper)
DefaultTypeMap.MatchNamesWithUnderscores = true;

var builder = WebApplication.CreateBuilder(args);

// ── 1. Configuración de Proxy Inverso (Nginx en DigitalOcean) ─────────────────
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// ── 2. Controladores ──────────────────────────────────────────────────────────
builder.Services.AddControllers();

// ── 3. Repositorios ───────────────────────────────────────────────────────────
builder.Services.AddScoped<IVisitasGeocercaRepository, VisitasGeocercaRepository>();
builder.Services.AddSingleton<IConfiguracionRepository, ConfiguracionRepository>();
builder.Services.AddSingleton<ICombustibleRepository, CombustibleRepository>();

// ── 4. SignalR ────────────────────────────────────────────────────────────────
builder.Services.AddSignalR();

// ── 5. Handlers de eventos ───────────────────────────────────────────────────
builder.Services.AddScoped<IGeofenceGeometryService, GeofenceGeometryService>();
builder.Services.AddScoped<IEventHandler, GeofenceEventHandler>();
builder.Services.AddScoped<IEventHandler, DeviceAlertEventHandler>();
builder.Services.AddScoped<EventHandlerRegistry>();

// ── 6. Background services de sondeo ─────────────────────────────────────────
builder.Services.AddHostedService<EventPollingService>();

// ── 7. WhatsApp, Sincronización con Traccar y Combustible (Osinergmin) ────────
builder.Services.AddHttpClient<IWhatsAppClient, WhatsAppClient>();
builder.Services.AddHttpClient<ITraccarSpeedLimitService, TraccarSpeedLimitService>();
builder.Services.AddHttpClient<ICombustibleService, CombustibleService>();
builder.Services.AddScoped<IWhatsAppNotificationService, WhatsAppNotificationService>();
builder.Services.AddHostedService<WhatsAppPollingService>();
builder.Services.AddHostedService<CombustibleDailyWorker>();

// ── 7b. Rate Limiting por IP para endpoints públicos de combustible ───────────
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsJsonAsync(
            new CombustibleErrorResponse { Mensaje = "Demasiadas solicitudes desde esta IP. Intente nuevamente en un minuto." },
            cancellationToken: token);
    };
    options.AddPolicy("CombustiblePublic", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });
});

// ── 8. Autenticación con Token Estático Permanente (y fallback JWT) ───────────
builder.Services.AddAuthentication("StaticToken")
    .AddScheme<AuthenticationSchemeOptions, StaticTokenAuthHandler>("StaticToken", null);

builder.Services.AddAuthorization();

// ── 9. Swagger / OpenAPI con autenticación Bearer ─────────────────────────────
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Geocerca Notifications & Reports Service",
        Version = "v1",
        Description = "Microservicio para alertas de geocerca en tiempo real (SignalR), notificaciones WhatsApp y reportes de visitas (visitas_geocerca)."
    });

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Description = "Ingrese el token estático permanente (por defecto: 'trackvel-static-token-2026'). Swagger antepondrá 'Bearer ' automáticamente.",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "StaticToken"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });

    var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath, includeControllerXmlComments: true);
    }
});

// ── 10. CORS configurable por variable de entorno ─────────────────────────────
var allowedOrigins = builder.Configuration.GetValue<string>("AllowedOrigins")
    ?? builder.Configuration.GetValue<string>("AllowedOrigin");

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (string.IsNullOrWhiteSpace(allowedOrigins) || allowedOrigins.Trim() == "*")
        {
            policy.SetIsOriginAllowed(_ => true);
        }
        else
        {
            var origins = allowedOrigins
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();
            policy.WithOrigins(origins);
        }

        policy.AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials(); // Requerido por SignalR WebSockets
    });
});

var app = builder.Build();

// ── Middleware Pipeline ──────────────────────────────────────────────────────

// Headers del proxy inverso (X-Forwarded-For, X-Forwarded-Proto) DEBE ir primero
app.UseForwardedHeaders();

app.UseCors();
app.UseRateLimiter();

// Swagger UI: configurable vía variable EnableSwagger (default: true).
// Configura PreSerializeFilters para que cuando se use detrás de Nginx, el botón 'Execute'
// agregue el prefijo /notificaciones-trackbell a todas las URLs de petición.
var enableSwagger = app.Configuration.GetValue("EnableSwagger", true);
if (enableSwagger)
{
    app.UseSwagger(c =>
    {
        c.PreSerializeFilters.Add((swaggerDoc, httpReq) =>
        {
            var prefix = httpReq.Headers["X-Forwarded-Prefix"].FirstOrDefault()
                         ?? app.Configuration.GetValue<string>("SwaggerPathBase");

            // Si viene a través de Nginx (detectado por encabezados X-Forwarded-* o host de producción)
            if (string.IsNullOrWhiteSpace(prefix) && (httpReq.Headers.ContainsKey("X-Forwarded-Proto") || httpReq.Headers.ContainsKey("X-Forwarded-For")))
            {
                prefix = "/notificaciones-trackbell";
            }

            if (!string.IsNullOrWhiteSpace(prefix))
            {
                swaggerDoc.Servers = new List<OpenApiServer>
                {
                    new OpenApiServer { Url = prefix.TrimEnd('/') }
                };
            }
        });
    });

    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("v1/swagger.json", "Geocerca Service v1");
        c.RoutePrefix = "swagger";
        c.DocumentTitle = "Geocerca Service - Swagger API Documentation";
    });
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHub<NotificationsHub>("/notificationsHub");

// Redirecciones relativas (para funcionar dentro o fuera del subpath de Nginx)
app.MapGet("/", () => Results.Redirect("swagger/index.html"));
app.MapGet("/swagger", () => Results.Redirect("swagger/index.html"));

// Monitor web de pruebas (soporta ubicación local /app y raíz ../)
app.MapGet("/monitor", (IWebHostEnvironment env) =>
{
    var localPath = Path.Combine(env.ContentRootPath, "test-signalr.html");
    var parentPath = Path.Combine(env.ContentRootPath, "..", "test-signalr.html");
    var targetPath = File.Exists(localPath) ? localPath : parentPath;

    return File.Exists(targetPath)
        ? Results.Content(File.ReadAllText(targetPath), "text/html; charset=utf-8")
        : Results.NotFound("test-signalr.html no encontrado");
});

// Endpoint de salud para Docker Healthcheck y monitor de DigitalOcean
app.MapGet("/health", async (ICombustibleRepository combustibleRepo, ICombustibleService combustibleSvc, CancellationToken ct) =>
{
    var ultimaFecha = await combustibleRepo.GetUltimaFechaGuardadaAsync(ct);
    var limaToday = DateOnly.FromDateTime(combustibleSvc.GetLimaNow());
    var alDia = DateOnly.TryParse(ultimaFecha, out var parsed) && (limaToday.DayNumber - parsed.DayNumber) <= 1;
    var snap = CombustibleStatusTracker.Snapshot();

    return Results.Ok(new
    {
        service = "GeocercaNotificationsService",
        status = "running",
        timestamp = DateTime.UtcNow,
        combustible = new
        {
            ultimaFechaGuardada = ultimaFecha,
            alDia,
            ultimoIntentoUtc = snap.UltimoIntentoUtc,
            ultimoError = snap.UltimoError
        }
    });
});

app.Run();
