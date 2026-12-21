namespace GeocercaNotificationsService.Models;

/// <summary>
/// Configuración del proceso diario de descarga de precios de combustible de Osinergmin.
/// Se carga desde variables de entorno Combustible__*.
/// </summary>
public sealed class CombustibleSettings
{
    public const string DefaultExcelUrl =
        "https://www.osinergmin.gob.pe/seccion/centro_documental/hidrocarburos/SCOP/SCOP-DOCS/{year}/Registro-precios/Ultimos-Precios-Registrados-EVPC.xlsx";

    public bool Habilitado { get; set; } = true;
    public string ExcelUrl { get; set; } = DefaultExcelUrl;
    public string HoraEjecucionLima { get; set; } = "23:00";
    public int MaxReintentos { get; set; } = 3;
    public int IntervaloReintentoMinutos { get; set; } = 30;
    public int TimeoutSeconds { get; set; } = 60;
    public int MinimoGrifosPorCombustible { get; set; } = 50;
    public int DiasVigenciaRegistro { get; set; } = 30;

    public static CombustibleSettings Load(IConfiguration configuration)
    {
        var url = configuration["Combustible:ExcelUrl"] ?? configuration["COMBUSTIBLE_EXCEL_URL"];
        var hora = configuration["Combustible:HoraEjecucionLima"] ?? configuration["COMBUSTIBLE_HORA_EJECUCION_LIMA"];

        return new CombustibleSettings
        {
            Habilitado = configuration.GetValue("Combustible:Habilitado", true),
            ExcelUrl = string.IsNullOrWhiteSpace(url) ? DefaultExcelUrl : url.Trim(),
            HoraEjecucionLima = string.IsNullOrWhiteSpace(hora) ? "23:00" : hora.Trim(),
            MaxReintentos = Math.Clamp(configuration.GetValue("Combustible:MaxReintentos", 3), 1, 5),
            IntervaloReintentoMinutos = Math.Clamp(configuration.GetValue("Combustible:IntervaloReintentoMinutos", 30), 5, 180),
            TimeoutSeconds = Math.Clamp(configuration.GetValue("Combustible:TimeoutSeconds", 60), 10, 300),
            MinimoGrifosPorCombustible = Math.Max(1, configuration.GetValue("Combustible:MinimoGrifosPorCombustible", 50)),
            DiasVigenciaRegistro = Math.Max(1, configuration.GetValue("Combustible:DiasVigenciaRegistro", 30))
        };
    }

    public string ResolveExcelUrl(int year) =>
        ExcelUrl.Replace("{year}", year.ToString(), StringComparison.OrdinalIgnoreCase);
}

public sealed class PrecioCombustibleItemDto
{
    public string Combustible { get; set; } = string.Empty;
    public decimal PrecioGalon { get; set; }
    public decimal Minimo { get; set; }
    public decimal Maximo { get; set; }
    public int Grifos { get; set; }
}

public sealed class PrecioCombustibleDiaResponse
{
    public string Fecha { get; set; } = string.Empty;
    public string? FechaPrecio { get; set; }
    public List<PrecioCombustibleItemDto> Precios { get; set; } = new();
}

public sealed class PrecioCombustibleRangoDiaDto
{
    public string Fecha { get; set; } = string.Empty;
    public decimal? Diesel { get; set; }
    public decimal? Regular { get; set; }
    public decimal? Premium { get; set; }
}

public sealed class PrecioCombustibleRangoResponse
{
    public List<PrecioCombustibleRangoDiaDto> Dias { get; set; } = new();
}

/// <summary>
/// Formato de error requerido por la especificación: { "mensaje": "..." }.
/// </summary>
public sealed class CombustibleErrorResponse
{
    public string Mensaje { get; set; } = string.Empty;
}

public sealed class CombustibleActualizacionResult
{
    public bool Exito { get; set; }
    public string Fecha { get; set; } = string.Empty;
    public string Mensaje { get; set; } = string.Empty;
    public List<PrecioCombustibleItemDto> Precios { get; set; } = new();
}
