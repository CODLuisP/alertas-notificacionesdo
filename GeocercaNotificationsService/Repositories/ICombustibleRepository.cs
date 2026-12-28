using GeocercaNotificationsService.Models;

namespace GeocercaNotificationsService.Repositories;

/// <summary>
/// Repositorio SQLite embebido para el histórico diario de precios de combustible en Lima.
/// </summary>
public interface ICombustibleRepository
{
    Task UpsertDiaAsync(string fecha, IReadOnlyList<PrecioCombustibleItemDto> precios, CancellationToken ct = default);
    Task<bool> HasFechaAsync(string fecha, CancellationToken ct = default);
    Task<string?> GetUltimaFechaGuardadaAsync(CancellationToken ct = default);
    Task<PrecioCombustibleDiaResponse> GetPreciosPorFechaAsync(string fechaSolicitada, CancellationToken ct = default);
    Task<PrecioCombustibleRangoResponse> GetPreciosPorRangoAsync(string desde, string hasta, CancellationToken ct = default);
}
