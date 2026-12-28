using System.Globalization;
using GeocercaNotificationsService.Models;
using GeocercaNotificationsService.Repositories;

namespace GeocercaNotificationsService.Services;

/// <summary>
/// Registro ligero en memoria del último estado de actualización de combustible,
/// expuesto en /health para monitoreo rápido sin tocar los endpoints /api/combustible/*.
/// </summary>
public static class CombustibleStatusTracker
{
    private static readonly object Sync = new();
    private static DateTime? _ultimoIntentoUtc;
    private static DateTime? _ultimoExitoUtc;
    private static string? _ultimaFechaExito;
    private static string? _ultimoError;

    public static void RecordSuccess(string fecha)
    {
        lock (Sync)
        {
            var now = DateTime.UtcNow;
            _ultimoIntentoUtc = now;
            _ultimoExitoUtc = now;
            _ultimaFechaExito = fecha;
            _ultimoError = null;
        }
    }

    public static void RecordFailure(string error)
    {
        lock (Sync)
        {
            _ultimoIntentoUtc = DateTime.UtcNow;
            _ultimoError = error;
        }
    }

    public static (DateTime? UltimoIntentoUtc, DateTime? UltimoExitoUtc, string? UltimaFechaExito, string? UltimoError) Snapshot()
    {
        lock (Sync)
        {
            return (_ultimoIntentoUtc, _ultimoExitoUtc, _ultimaFechaExito, _ultimoError);
        }
    }
}

/// <summary>
/// Worker diario robusto con chequeo periódico cada 15 minutos (en vez de un único Task.Delay de 24 h).
/// A partir de la hora objetivo (por defecto 23:00 America/Lima), si el día actual aún no está guardado
/// en SQLite, descarga el Excel de Osinergmin con un máximo de 3 intentos espaciados cada 30 minutos.
/// </summary>
public sealed class CombustibleDailyWorker : BackgroundService
{
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ICombustibleRepository _repository;
    private readonly ILogger<CombustibleDailyWorker> _logger;

    private DateOnly? _fechaTracking;
    private int _intentosHoy;
    private DateTime _ultimoIntentoUtc = DateTime.MinValue;
    private bool _errorAgotadoLogueado;

    public CombustibleDailyWorker(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ICombustibleRepository repository,
        ILogger<CombustibleDailyWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _repository = repository;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = CombustibleSettings.Load(_configuration);
        if (!settings.Habilitado)
        {
            _logger.LogInformation("[COMBUSTIBLE] CombustibleDailyWorker deshabilitado por configuración (Combustible:Habilitado=false).");
            return;
        }

        _logger.LogInformation(
            "[COMBUSTIBLE] CombustibleDailyWorker iniciado (chequeo cada {CheckMin} min). Hora objetivo: {Hora} (America/Lima), máx {Max} intentos/día cada {Intervalo} min.",
            (int)CheckInterval.TotalMinutes, settings.HoraEjecucionLima, settings.MaxReintentos, settings.IntervaloReintentoMinutos);

        // Pequeña pausa inicial al arrancar para no competir con el startup
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        await TryProcessIfDueAsync(stoppingToken);

        using var timer = new PeriodicTimer(CheckInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await TryProcessIfDueAsync(stoppingToken);
        }
    }

    private async Task TryProcessIfDueAsync(CancellationToken ct)
    {
        try
        {
            var settings = CombustibleSettings.Load(_configuration);
            if (!settings.Habilitado) return;

            if (!TimeOnly.TryParseExact(settings.HoraEjecucionLima, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var targetTime))
            {
                targetTime = new TimeOnly(23, 0);
            }

            using var scope = _scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ICombustibleService>();
            var limaNow = service.GetLimaNow();
            var today = DateOnly.FromDateTime(limaNow);

            // Solo actúa a partir de la hora objetivo (por defecto 23:00 Perú).
            // Si aún es antes de la hora objetivo pero faltó el día de ayer (ej. un reintento que cruzó medianoche
            // hasta las 01:30 AM), permite completar el día de ayer dentro de esa ventana corta.
            DateOnly targetDate;
            if (TimeOnly.FromDateTime(limaNow) >= targetTime)
            {
                targetDate = today;
            }
            else if (limaNow.Hour < 2)
            {
                targetDate = today.AddDays(-1);
            }
            else
            {
                return;
            }

            // Reiniciar contadores cuando cambia la fecha objetivo
            if (_fechaTracking != targetDate)
            {
                _fechaTracking = targetDate;
                _intentosHoy = 0;
                _ultimoIntentoUtc = DateTime.MinValue;
                _errorAgotadoLogueado = false;
            }

            var fechaStr = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // Si ya está guardado en SQLite, no consultamos a Osinergmin
            if (await _repository.HasFechaAsync(fechaStr, ct))
            {
                return;
            }

            // Respetar máximo de reintentos diarios para no saturar a Osinergmin
            if (_intentosHoy >= settings.MaxReintentos)
            {
                if (!_errorAgotadoLogueado)
                {
                    _errorAgotadoLogueado = true;
                    _logger.LogError(
                        "[COMBUSTIBLE][ERROR] Se agotaron los {Max} intentos diarios para {Fecha}. No se volverá a consultar Osinergmin hasta el próximo ciclo.",
                        settings.MaxReintentos, fechaStr);
                }
                return;
            }

            // Respetar espaciado mínimo entre reintentos (default 30 min)
            if (_intentosHoy > 0 && (DateTime.UtcNow - _ultimoIntentoUtc) < TimeSpan.FromMinutes(settings.IntervaloReintentoMinutos))
            {
                return;
            }

            _intentosHoy++;
            _ultimoIntentoUtc = DateTime.UtcNow;

            var result = await service.ActualizarDesdeOsinergminAsync(ct, targetDate);
            if (!result.Exito)
            {
                _logger.LogWarning(
                    "[COMBUSTIBLE][WARN] Intento {Intento}/{Max} falló para {Fecha}: {Mensaje}. Próximo reintento en ~{Minutos} min.",
                    _intentosHoy, settings.MaxReintentos, fechaStr, result.Mensaje, settings.IntervaloReintentoMinutos);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Apagado normal del contenedor
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[COMBUSTIBLE][ERROR] Error inesperado en CombustibleDailyWorker.");
            CombustibleStatusTracker.RecordFailure(ex.Message);
        }
    }
}
