using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using ExcelDataReader;
using GeocercaNotificationsService.Models;
using GeocercaNotificationsService.Repositories;

namespace GeocercaNotificationsService.Services;

/// <summary>
/// Descarga y procesa el Excel diario de Osinergmin (Ultimos-Precios-Registrados-EVPC.xlsx)
/// para obtener el precio mediano por galón en Lima de diésel, regular y premium.
/// </summary>
public sealed class CombustibleService : ICombustibleService
{
    static CombustibleService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly TimeZoneInfo LimaTimeZone = ResolveLimaTimeZone();

    private static readonly string[] RequiredColumns =
    {
        "DEPARTAMENTO",
        "PROVINCIA",
        "COD_PRODUCTO",
        "PRODUCTO_ACTIVO",
        "ULT_PRECIO_DIF_CERO",
        "FCHA_REGISTRO",
        "PRECIO_VENTA"
    };

    private static readonly string[] DateFormats =
    {
        "dd/MM/yyyy",
        "d/M/yyyy",
        "dd/MM/yyyy HH:mm:ss",
        "dd/MM/yyyy H:mm:ss",
        "dd/MM/yyyy HH:mm",
        "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-ddTHH:mm:ss",
        "dd-MM-yyyy",
        "dd-MM-yyyy HH:mm:ss",
        "MM/dd/yyyy",
        "yyyyMMdd"
    };

    private readonly HttpClient _httpClient;
    private readonly ICombustibleRepository _repository;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CombustibleService> _logger;

    public CombustibleService(
        HttpClient httpClient,
        ICombustibleRepository repository,
        IConfiguration configuration,
        ILogger<CombustibleService> logger)
    {
        _httpClient = httpClient;
        _repository = repository;
        _configuration = configuration;
        _logger = logger;
    }

    public DateTime GetLimaNow() =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, LimaTimeZone);

    public async Task<CombustibleActualizacionResult> ActualizarDesdeOsinergminAsync(
        CancellationToken ct = default,
        DateOnly? fechaObjetivoPeru = null)
    {
        var settings = CombustibleSettings.Load(_configuration);
        var limaNow = GetLimaNow();
        var fechaHoy = fechaObjetivoPeru ?? DateOnly.FromDateTime(limaNow);
        var fechaStr = fechaHoy.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var url = settings.ResolveExcelUrl(fechaHoy.Year);

        _logger.LogInformation("[COMBUSTIBLE] Descargando Excel de Osinergmin para fecha {Fecha}: {Url}", fechaStr, url);

        byte[] excelBytes;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            request.Headers.AcceptLanguage.ParseAdd("es-PE,es;q=0.9");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                var msg = $"Osinergmin respondió HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).";
                _logger.LogError("[COMBUSTIBLE][ERROR] Error descargando Excel de Osinergmin: {Mensaje}", msg);
                CombustibleStatusTracker.RecordFailure(msg);
                return new CombustibleActualizacionResult { Exito = false, Fecha = fechaStr, Mensaje = msg };
            }

            excelBytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var msg = $"Tiempo de espera agotado ({settings.TimeoutSeconds}s) al descargar Excel de Osinergmin.";
            _logger.LogError("[COMBUSTIBLE][ERROR] {Mensaje}", msg);
            CombustibleStatusTracker.RecordFailure(msg);
            return new CombustibleActualizacionResult { Exito = false, Fecha = fechaStr, Mensaje = msg };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var msg = $"Error de red al descargar Excel de Osinergmin: {ex.Message}";
            _logger.LogError(ex, "[COMBUSTIBLE][ERROR] Fallo de descarga desde Osinergmin");
            CombustibleStatusTracker.RecordFailure(msg);
            return new CombustibleActualizacionResult { Exito = false, Fecha = fechaStr, Mensaje = msg };
        }

        if (excelBytes.Length < 1024)
        {
            var msg = $"Archivo descargado demasiado pequeño ({excelBytes.Length} bytes).";
            _logger.LogError("[COMBUSTIBLE][ERROR] {Mensaje}", msg);
            CombustibleStatusTracker.RecordFailure(msg);
            return new CombustibleActualizacionResult { Exito = false, Fecha = fechaStr, Mensaje = msg };
        }

        CombustibleActualizacionResult parsed;
        try
        {
            await using var ms = new MemoryStream(excelBytes, writable: false);
            parsed = ParseExcelStream(
                ms,
                fechaHoy,
                settings.DiasVigenciaRegistro,
                settings.MinimoGrifosPorCombustible);
        }
        catch (Exception ex)
        {
            var msg = $"Error al procesar el archivo Excel de Osinergmin: {ex.Message}";
            _logger.LogError(ex, "[COMBUSTIBLE][ERROR] Fallo al leer Excel de Osinergmin");
            CombustibleStatusTracker.RecordFailure(msg);
            return new CombustibleActualizacionResult { Exito = false, Fecha = fechaStr, Mensaje = msg };
        }

        if (!parsed.Exito)
        {
            _logger.LogError("[COMBUSTIBLE][ERROR] Validación de Excel de Osinergmin falló (no se guardó nada): {Mensaje}", parsed.Mensaje);
            CombustibleStatusTracker.RecordFailure(parsed.Mensaje);
            return parsed;
        }

        await _repository.UpsertDiaAsync(fechaStr, parsed.Precios, ct);
        CombustibleStatusTracker.RecordSuccess(fechaStr);

        _logger.LogInformation(
            "[COMBUSTIBLE][OK] Precios de combustible guardados para {Fecha}: {Resumen}",
            fechaStr,
            string.Join(" | ", parsed.Precios.Select(p => $"{p.Combustible}={p.PrecioGalon:F2} ({p.Grifos} grifos)")));

        return parsed;
    }

    public CombustibleActualizacionResult ParseExcelStream(
        Stream excelStream,
        DateOnly fechaReferenciaPeru,
        int diasVigencia = 30,
        int minimoGrifos = 50)
    {
        var fechaStr = fechaReferenciaPeru.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var fechaMinima = fechaReferenciaPeru.AddDays(-diasVigencia);

        using var reader = ExcelReaderFactory.CreateOpenXmlReader(excelStream);

        // 1. Buscar la fila de encabezados (en las primeras 15 filas por si hay títulos arriba)
        Dictionary<string, int>? columnIndexes = null;
        int scannedRows = 0;

        while (scannedRows < 15 && reader.Read())
        {
            scannedRows++;
            var candidate = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int col = 0; col < reader.FieldCount; col++)
            {
                var header = reader.GetValue(col)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(header) && !candidate.ContainsKey(header))
                {
                    candidate[header] = col;
                }
            }

            if (RequiredColumns.All(candidate.ContainsKey))
            {
                columnIndexes = candidate;
                break;
            }
        }

        if (columnIndexes is null)
        {
            return new CombustibleActualizacionResult
            {
                Exito = false,
                Fecha = fechaStr,
                Mensaje = $"Faltan columnas requeridas en el Excel de Osinergmin ({string.Join(", ", RequiredColumns)})."
            };
        }

        int idxDepto = columnIndexes["DEPARTAMENTO"];
        int idxProv = columnIndexes["PROVINCIA"];
        int idxCodProd = columnIndexes["COD_PRODUCTO"];
        int idxActivo = columnIndexes["PRODUCTO_ACTIVO"];
        int idxDifCero = columnIndexes["ULT_PRECIO_DIF_CERO"];
        int idxFechaReg = columnIndexes["FCHA_REGISTRO"];
        int idxPrecio = columnIndexes["PRECIO_VENTA"];

        var buckets = new Dictionary<string, List<decimal>>(StringComparer.Ordinal)
        {
            ["diesel"] = new List<decimal>(1024),
            ["regular"] = new List<decimal>(1024),
            ["premium"] = new List<decimal>(1024)
        };

        // 2. Recorrer las filas y aplicar exactamente las 6 condiciones del documento
        while (reader.Read())
        {
            var depto = reader.GetValue(idxDepto)?.ToString()?.Trim();
            if (!string.Equals(depto, "LIMA", StringComparison.OrdinalIgnoreCase))
                continue;

            var prov = reader.GetValue(idxProv)?.ToString()?.Trim();
            if (!string.Equals(prov, "LIMA", StringComparison.OrdinalIgnoreCase))
                continue;

            var combustible = MapCodigoProducto(reader.GetValue(idxCodProd));
            if (combustible is null)
                continue;

            var activo = reader.GetValue(idxActivo)?.ToString()?.Trim();
            if (!IsSi(activo))
                continue;

            var difCero = reader.GetValue(idxDifCero)?.ToString()?.Trim();
            if (!IsSi(difCero))
                continue;

            if (!TryParseFechaRegistro(reader.GetValue(idxFechaReg), out var fechaRegistro))
                continue;

            if (fechaRegistro < fechaMinima)
                continue;

            if (!TryParsePrecio(reader.GetValue(idxPrecio), out var precio))
                continue;

            if (precio < 10m || precio > 40m)
                continue;

            buckets[combustible].Add(precio);
        }

        // 3. Validar mínimo de grifos por combustible (default 50)
        var faltantes = buckets
            .Where(kv => kv.Value.Count < minimoGrifos)
            .Select(kv => $"{kv.Key}={kv.Value.Count}")
            .ToList();

        if (faltantes.Count > 0)
        {
            return new CombustibleActualizacionResult
            {
                Exito = false,
                Fecha = fechaStr,
                Mensaje = $"Cantidad insuficiente de grifos (mínimo {minimoGrifos}): {string.Join(", ", faltantes)}."
            };
        }

        // 4. Calcular mediana, mínimo, máximo y cantidad de grifos
        var resultados = new List<PrecioCombustibleItemDto>(3);
        foreach (var comb in new[] { "diesel", "regular", "premium" })
        {
            var valores = buckets[comb];
            valores.Sort();

            var n = valores.Count;
            var mediana = (n % 2 == 1)
                ? valores[n / 2]
                : (valores[(n / 2) - 1] + valores[n / 2]) / 2m;

            resultados.Add(new PrecioCombustibleItemDto
            {
                Combustible = comb,
                PrecioGalon = Math.Round(mediana, 2, MidpointRounding.AwayFromZero),
                Minimo = Math.Round(valores[0], 2, MidpointRounding.AwayFromZero),
                Maximo = Math.Round(valores[n - 1], 2, MidpointRounding.AwayFromZero),
                Grifos = n
            });
        }

        return new CombustibleActualizacionResult
        {
            Exito = true,
            Fecha = fechaStr,
            Mensaje = "Precios actualizados correctamente desde Osinergmin.",
            Precios = resultados
        };
    }

    private static string? MapCodigoProducto(object? raw)
    {
        if (raw is null) return null;

        string code;
        if (raw is double d)
        {
            code = Convert.ToInt64(Math.Truncate(d)).ToString(CultureInfo.InvariantCulture);
        }
        else if (raw is decimal dec)
        {
            code = Convert.ToInt64(Math.Truncate(dec)).ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            code = raw.ToString()?.Trim() ?? string.Empty;
        }

        return code switch
        {
            "40" => "diesel",
            "126" => "regular",
            "127" => "premium",
            _ => null
        };
    }

    private static bool IsSi(string? val) =>
        string.Equals(val, "SI", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(val, "SÍ", StringComparison.OrdinalIgnoreCase);

    private static bool TryParseFechaRegistro(object? raw, out DateOnly fecha)
    {
        fecha = default;
        if (raw is null) return false;

        if (raw is DateTime dt)
        {
            fecha = DateOnly.FromDateTime(dt);
            return true;
        }

        if (raw is double oaDate && oaDate > 20000 && oaDate < 80000)
        {
            try
            {
                fecha = DateOnly.FromDateTime(DateTime.FromOADate(oaDate));
                return true;
            }
            catch
            {
                return false;
            }
        }

        var text = raw.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedExact))
        {
            fecha = DateOnly.FromDateTime(parsedExact);
            return true;
        }

        if (DateTime.TryParse(text, new CultureInfo("es-PE"), DateTimeStyles.None, out var parsedEs))
        {
            fecha = DateOnly.FromDateTime(parsedEs);
            return true;
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedInv))
        {
            fecha = DateOnly.FromDateTime(parsedInv);
            return true;
        }

        return false;
    }

    private static bool TryParsePrecio(object? raw, out decimal precio)
    {
        precio = 0m;
        if (raw is null) return false;

        if (raw is double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d)) return false;
            precio = Convert.ToDecimal(d);
            return true;
        }

        if (raw is decimal dec)
        {
            precio = dec;
            return true;
        }

        if (raw is int i)
        {
            precio = i;
            return true;
        }

        var text = raw.ToString()?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return false;

        // Normalizar separador decimal
        if (decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out precio))
            return true;

        var normalized = text.Replace(',', '.');
        return decimal.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out precio);
    }

    private static TimeZoneInfo ResolveLimaTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/Lima");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("SA Pacific Standard Time");
        }
    }
}
