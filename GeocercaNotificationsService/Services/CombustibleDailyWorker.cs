using System.Globalization;
using GeocercaNotificationsService.Models;

namespace GeocercaNotificationsService.Services;

/// <summary>
/// Worker diario que descarga una vez al día (por defecto a las 23:00 hora de Perú)
/// el Excel de precios de combustible de Osinergmin, con reintentos espaciados cada 30 min.
/// </summary>
public sealed class CombustibleDailyWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CombustibleDailyWorker> _logger;

    public CombustibleDailyWorker(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<CombustibleDailyWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = CombustibleSettings.Load(_configuration);
        if (!settings.Habilitado)
        {
            _logger.LogInformation("CombustibleDailyWorker deshabilitado por configuración (Combustible:Habilitado=false).");
            return;
        }

        _logger.LogInformation(
            "CombustibleDailyWorker iniciado. Ejecución diaria programada a las {Hora} (America/Lima), máx {Max} reintentos cada {Intervalo} min.",
            settings.HoraEjecucionLima, settings.MaxReintentos, settings.IntervaloReintentoMinutos);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var currentSettings = CombustibleSettings.Load(_configuration);
                var delay = CalculateDelayUntilNextRun(currentSettings.HoraEjecucionLima);

                _logger.LogInformation(
                    "Próxima descarga de precios de combustible en {Horas:F2} horas (hora objetivo: {Hora} America/Lima).",
                    delay.TotalHours, currentSettings.HoraEjecucionLima);

                await Task.Delay(delay, stoppingToken);

                await RunWithRetriesAsync(currentSettings, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error inesperado en el ciclo de CombustibleDailyWorker.");
                await Task.Delay(TimeSpan.FromMinutes(15), stoppingToken);
            }
        }
    }

    private async Task RunWithRetriesAsync(CombustibleSettings settings, CancellationToken ct)
    {
        for (int intento = 1; intento <= settings.MaxReintentos; intento++)
        {
            if (ct.IsCancellationRequested) return;

            using var scope = _scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ICombustibleService>();

            var result = await service.ActualizarDesdeOsinergminAsync(ct);
            if (result.Exito)
            {
                return;
            }

            if (intento < settings.MaxReintentos)
            {
                _logger.LogWarning(
                    "Intento {Intento}/{Max} de descarga de combustible falló ({Mensaje}). Reintentando en {Minutos} minutos.",
                    intento, settings.MaxReintentos, result.Mensaje, settings.IntervaloReintentoMinutos);

                await Task.Delay(TimeSpan.FromMinutes(settings.IntervaloReintentoMinutos), ct);
            }
            else
            {
                _logger.LogError(
                    "Se agotaron los {Max} intentos diarios de descarga de combustible. Último error: {Mensaje}",
                    settings.MaxReintentos, result.Mensaje);
            }
        }
    }

    private TimeSpan CalculateDelayUntilNextRun(string horaEjecucionLima)
    {
        if (!TimeOnly.TryParseExact(horaEjecucionLima, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetTime))
        {
            targetTime = new TimeOnly(23, 0);
        }

        using var scope = _scopeFactory.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ICombustibleService>();
        var limaNow = service.GetLimaNow();

        var nextRun = limaNow.Date.Add(targetTime.ToTimeSpan());
        if (nextRun <= limaNow.AddSeconds(5))
        {
            nextRun = nextRun.AddDays(1);
        }

        return nextRun - limaNow;
    }
}
