using GeocercaNotificationsService.Models;

namespace GeocercaNotificationsService.Services;

public interface ICombustibleService
{
    /// <summary>
    /// Descarga el Excel de Osinergmin, calcula mediana/mínimo/máximo/grifos para Lima
    /// y guarda los 3 registros del día actual (hora de Perú) en SQLite.
    /// </summary>
    Task<CombustibleActualizacionResult> ActualizarDesdeOsinergminAsync(CancellationToken ct = default);

    /// <summary>
    /// Parsea un stream de Excel .xlsx de Osinergmin aplicando todas las reglas de filtrado y validación.
    /// </summary>
    CombustibleActualizacionResult ParseExcelStream(
        Stream excelStream,
        DateOnly fechaReferenciaPeru,
        int diasVigencia = 30,
        int minimoGrifos = 50);

    /// <summary>
    /// Devuelve la fecha y hora actual en zona horaria America/Lima.
    /// </summary>
    DateTime GetLimaNow();
}
