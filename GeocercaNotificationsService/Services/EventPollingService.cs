using Dapper;
using GeocercaNotificationsService.Handlers;
using GeocercaNotificationsService.Models;
using MySqlConnector;

namespace GeocercaNotificationsService.Services;

/// <summary>
/// Servicio en background que sondea la tabla deviceevent cada PollingIntervalSeconds
/// buscando eventos pendientes (isEnviado = 0) y los despacha al handler correspondiente.
/// </summary>
public sealed class EventPollingService : BackgroundService
{
    private const int PollingBatchLimit = 100;

    private static readonly HashSet<string> GeofenceEventTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "geofenceEnter",
        "geofenceExit"
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<EventPollingService> _logger;

    public EventPollingService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<EventPollingService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pollingInterval = _configuration.GetValue("PollingIntervalSeconds", 2);
        _logger.LogInformation(
            "EventPollingService iniciado. Intervalo de sondeo: {Interval}s", pollingInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAndProcessAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Error no controlado en el ciclo de sondeo");
            }

            await Task.Delay(TimeSpan.FromSeconds(pollingInterval), stoppingToken);
        }

        _logger.LogInformation("EventPollingService detenido.");
    }

    private async Task PollAndProcessAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<EventHandlerRegistry>();
        var supportedTypes = registry.SupportedEventTypes;

        if (supportedTypes.Count == 0)
        {
            _logger.LogDebug("No hay handlers registrados, saltando ciclo");
            return;
        }

        // Separar geocercas (sin filtro de antigüedad para no perder visitas_geocerca)
        // del resto de alertas (solo dentro de la ventana AlertMaxAgeMinutes) en ramas
        // independientes con UNION ALL para que MySQL use idx_deviceevent_enviado_tipo_tiempo.
        var maxAgeMinutes = _configuration.GetValue("AlertMaxAgeMinutes", 5);
        var minAlertServerTime = maxAgeMinutes > 0
            ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (maxAgeMinutes * 60L)
            : 0L;

        var geofenceTypes = supportedTypes.Where(t => GeofenceEventTypes.Contains(t)).ToList();
        var otherTypes = supportedTypes.Where(t => !GeofenceEventTypes.Contains(t)).ToList();

        var parameters = new DynamicParameters();
        var branches = new List<string>(2);

        if (geofenceTypes.Count > 0)
        {
            var geoInClause = string.Join(", ", geofenceTypes.Select((_, i) => $"@geoType{i}"));
            for (int i = 0; i < geofenceTypes.Count; i++)
            {
                parameters.Add($"geoType{i}", geofenceTypes[i]);
            }

            branches.Add($"""
                SELECT * FROM deviceevent
                WHERE isEnviado = 0
                  AND eventType IN ({geoInClause})
                ORDER BY serverTime ASC
                LIMIT {PollingBatchLimit}
                """);
        }

        if (otherTypes.Count > 0)
        {
            var otherInClause = string.Join(", ", otherTypes.Select((_, i) => $"@otherType{i}"));
            for (int i = 0; i < otherTypes.Count; i++)
            {
                parameters.Add($"otherType{i}", otherTypes[i]);
            }

            parameters.Add("MinAlertServerTime", minAlertServerTime);

            branches.Add($"""
                SELECT * FROM deviceevent
                WHERE isEnviado = 0
                  AND eventType IN ({otherInClause})
                  AND serverTime >= @MinAlertServerTime
                ORDER BY serverTime ASC
                LIMIT {PollingBatchLimit}
                """);
        }

        var sql = branches.Count == 1
            ? branches[0]
            : $"""
                ({branches[0]})
                UNION ALL
                ({branches[1]})
                ORDER BY serverTime ASC
                LIMIT {PollingBatchLimit}
                """;

        var connectionString = _configuration.GetConnectionString("GtsDatabase");
        await using var connection = new MySqlConnection(connectionString);
        await connection.OpenAsync(ct);

        var events = (await connection.QueryAsync<DeviceEvent>(sql, parameters)).ToList();

        if (events.Count > 0)
        {
            _logger.LogInformation(
                "Ciclo de sondeo: {Count} evento(s) pendiente(s) encontrado(s)", events.Count);
        }

        foreach (var evt in events)
        {
            try
            {
                var handler = registry.GetHandler(evt.EventType);
                if (handler is null)
                {
                    _logger.LogWarning(
                        "Sin handler para eventType='{EventType}', evento id={EventId}",
                        evt.EventType, evt.Id);
                    continue;
                }

                var success = await handler.HandleAsync(evt, ct);

                if (success)
                {
                    await connection.ExecuteAsync(
                        "UPDATE deviceevent SET isEnviado = 1 WHERE id = @Id",
                        new { evt.Id });

                    _logger.LogDebug(
                        "Evento id={EventId} ({EventType}) enviado y marcado como isEnviado=1",
                        evt.Id, evt.EventType);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex,
                    "Error al procesar evento id={EventId} ({EventType}). " +
                    "Se reintentará en el próximo ciclo.",
                    evt.Id, evt.EventType);
                // La fila se queda con isEnviado = 0, se reintentará
            }
        }
    }
}
