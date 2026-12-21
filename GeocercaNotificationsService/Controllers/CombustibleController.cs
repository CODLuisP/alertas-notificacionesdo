using System.Globalization;
using GeocercaNotificationsService.Models;
using GeocercaNotificationsService.Repositories;
using GeocercaNotificationsService.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace GeocercaNotificationsService.Controllers;

/// <summary>
/// API pública (solo lectura, sin token, con límite por IP) para consultar el precio diario
/// del galón de combustible en Lima (diésel, regular y premium) publicado por Osinergmin.
/// </summary>
[Route("api/combustible")]
[ApiController]
[Produces("application/json")]
public sealed class CombustibleController : ControllerBase
{
    private const int MaxRangeDays = 366;

    private readonly ICombustibleRepository _repository;
    private readonly ICombustibleService _service;
    private readonly ILogger<CombustibleController> _logger;

    public CombustibleController(
        ICombustibleRepository repository,
        ICombustibleService service,
        ILogger<CombustibleController> logger)
    {
        _repository = repository;
        _service = service;
        _logger = logger;
    }

    /// <summary>
    /// Obtiene el precio del combustible en Lima para una fecha específica (o el día más cercano disponible).
    /// Endpoint público sin token.
    /// </summary>
    /// <param name="fecha">Fecha en formato YYYY-MM-DD (opcional; por defecto hoy en hora de Perú).</param>
    /// <param name="ct">Token de cancelación.</param>
    [HttpGet("precios")]
    [AllowAnonymous]
    [EnableRateLimiting("CombustiblePublic")]
    [ProducesResponseType(typeof(PrecioCombustibleDiaResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CombustibleErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(CombustibleErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetPreciosPorDia(
        [FromQuery] string? fecha = null,
        CancellationToken ct = default)
    {
        string fechaNormalizada;
        if (string.IsNullOrWhiteSpace(fecha))
        {
            fechaNormalizada = DateOnly.FromDateTime(_service.GetLimaNow())
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        else if (DateOnly.TryParseExact(fecha.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            fechaNormalizada = parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        else
        {
            return BadRequest(new CombustibleErrorResponse
            {
                Mensaje = "El parámetro 'fecha' es inválido. Use el formato YYYY-MM-DD."
            });
        }

        try
        {
            var result = await _repository.GetPreciosPorFechaAsync(fechaNormalizada, ct);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al consultar precios de combustible para fecha={Fecha}", fechaNormalizada);
            return StatusCode(500, new CombustibleErrorResponse
            {
                Mensaje = "Error interno al consultar los precios de combustible."
            });
        }
    }

    /// <summary>
    /// Obtiene el historial de precios guardados en un rango de fechas (máximo 366 días).
    /// Endpoint público sin token.
    /// </summary>
    /// <param name="desde">Fecha inicio obligatoria (YYYY-MM-DD).</param>
    /// <param name="hasta">Fecha fin obligatoria (YYYY-MM-DD).</param>
    /// <param name="ct">Token de cancelación.</param>
    [HttpGet("precios/rango")]
    [AllowAnonymous]
    [EnableRateLimiting("CombustiblePublic")]
    [ProducesResponseType(typeof(PrecioCombustibleRangoResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CombustibleErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(CombustibleErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetPreciosPorRango(
        [FromQuery] string? desde = null,
        [FromQuery] string? hasta = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(desde) || string.IsNullOrWhiteSpace(hasta))
        {
            return BadRequest(new CombustibleErrorResponse
            {
                Mensaje = "Los parámetros 'desde' y 'hasta' son obligatorios en formato YYYY-MM-DD."
            });
        }

        if (!DateOnly.TryParseExact(desde.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fechaDesde))
        {
            return BadRequest(new CombustibleErrorResponse
            {
                Mensaje = "El parámetro 'desde' es inválido. Use el formato YYYY-MM-DD."
            });
        }

        if (!DateOnly.TryParseExact(hasta.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fechaHasta))
        {
            return BadRequest(new CombustibleErrorResponse
            {
                Mensaje = "El parámetro 'hasta' es inválido. Use el formato YYYY-MM-DD."
            });
        }

        if (fechaDesde > fechaHasta)
        {
            return BadRequest(new CombustibleErrorResponse
            {
                Mensaje = "La fecha 'desde' no puede ser posterior a 'hasta'."
            });
        }

        var totalDias = (fechaHasta.DayNumber - fechaDesde.DayNumber) + 1;
        if (totalDias > MaxRangeDays)
        {
            return BadRequest(new CombustibleErrorResponse
            {
                Mensaje = $"El rango máximo permitido es de {MaxRangeDays} días."
            });
        }

        try
        {
            var result = await _repository.GetPreciosPorRangoAsync(
                fechaDesde.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                fechaHasta.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ct);

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al consultar rango de combustible desde={Desde} hasta={Hasta}", desde, hasta);
            return StatusCode(500, new CombustibleErrorResponse
            {
                Mensaje = "Error interno al consultar el rango de precios de combustible."
            });
        }
    }

    /// <summary>
    /// Ejecuta manualmente la descarga y guardado del Excel de Osinergmin para el día actual (hora de Perú).
    /// Protegido con token Bearer para evitar abuso externo.
    /// </summary>
    [HttpPost("actualizar")]
    [Authorize]
    [ProducesResponseType(typeof(CombustibleActualizacionResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(CombustibleErrorResponse), StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> ActualizarManualmente(CancellationToken ct = default)
    {
        try
        {
            var result = await _service.ActualizarDesdeOsinergminAsync(ct);
            if (!result.Exito)
            {
                return StatusCode(502, new CombustibleErrorResponse { Mensaje = result.Mensaje });
            }

            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error en actualización manual de precios de combustible");
            return StatusCode(500, new CombustibleErrorResponse
            {
                Mensaje = "Error interno al actualizar los precios de combustible."
            });
        }
    }
}
