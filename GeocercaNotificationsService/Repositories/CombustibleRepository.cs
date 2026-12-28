using Dapper;
using GeocercaNotificationsService.Models;
using Microsoft.Data.Sqlite;

namespace GeocercaNotificationsService.Repositories;

/// <summary>
/// Persistencia en SQLite (misma base embebida config.db, tabla precio_combustible_diario).
/// </summary>
public sealed class CombustibleRepository : ICombustibleRepository
{
    private static readonly string[] OrdenCombustibles = { "diesel", "regular", "premium" };

    private readonly string _connectionString;
    private readonly ILogger<CombustibleRepository> _logger;

    public CombustibleRepository(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        ILogger<CombustibleRepository> logger)
    {
        _logger = logger;

        var configuredPath = configuration.GetValue<string>("ConfigDatabasePath");
        var dbPath = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(environment.ContentRootPath, "data", "config.db")
            : configuredPath;

        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection CreateConnection() => new(_connectionString);

    private void InitializeSchema()
    {
        using var conn = CreateConnection();
        conn.Open();

        conn.Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS precio_combustible_diario (
                fecha        TEXT    NOT NULL,
                combustible  TEXT    NOT NULL,
                precio_galon REAL    NOT NULL,
                minimo       REAL    NOT NULL,
                maximo       REAL    NOT NULL,
                grifos       INTEGER NOT NULL,
                updated_at   TEXT    NOT NULL,
                PRIMARY KEY (fecha, combustible)
            );
            """);

        _logger.LogInformation("Tabla SQLite precio_combustible_diario lista.");
    }

    public async Task UpsertDiaAsync(
        string fecha,
        IReadOnlyList<PrecioCombustibleItemDto> precios,
        CancellationToken ct = default)
    {
        var now = DateTime.UtcNow.ToString("o");

        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        const string sql = """
            INSERT INTO precio_combustible_diario (fecha, combustible, precio_galon, minimo, maximo, grifos, updated_at)
            VALUES (@Fecha, @Combustible, @PrecioGalon, @Minimo, @Maximo, @Grifos, @UpdatedAt)
            ON CONFLICT(fecha, combustible) DO UPDATE SET
                precio_galon = excluded.precio_galon,
                minimo       = excluded.minimo,
                maximo       = excluded.maximo,
                grifos       = excluded.grifos,
                updated_at   = excluded.updated_at
            """;

        foreach (var item in precios)
        {
            await conn.ExecuteAsync(new CommandDefinition(sql, new
            {
                Fecha = fecha,
                Combustible = item.Combustible.ToLowerInvariant(),
                PrecioGalon = (double)item.PrecioGalon,
                Minimo = (double)item.Minimo,
                Maximo = (double)item.Maximo,
                item.Grifos,
                UpdatedAt = now
            }, transaction: tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
    }

    public async Task<bool> HasFechaAsync(string fecha, CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);

        var count = await conn.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM precio_combustible_diario WHERE fecha = @Fecha",
            new { Fecha = fecha }, cancellationToken: ct));

        return count >= 3;
    }

    public async Task<string?> GetUltimaFechaGuardadaAsync(CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);

        return await conn.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
            "SELECT MAX(fecha) FROM precio_combustible_diario",
            cancellationToken: ct));
    }

    public async Task<PrecioCombustibleDiaResponse> GetPreciosPorFechaAsync(
        string fechaSolicitada,
        CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);

        // 1. Buscar fecha exacta o el último día anterior guardado
        var fechaUsada = await conn.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
            SELECT fecha
            FROM precio_combustible_diario
            WHERE fecha <= @Fecha
            ORDER BY fecha DESC
            LIMIT 1
            """, new { Fecha = fechaSolicitada }, cancellationToken: ct));

        // 2. Si la fecha solicitada es anterior al primer día guardado, usar el primero disponible
        if (string.IsNullOrWhiteSpace(fechaUsada))
        {
            fechaUsada = await conn.QueryFirstOrDefaultAsync<string>(new CommandDefinition("""
                SELECT fecha
                FROM precio_combustible_diario
                ORDER BY fecha ASC
                LIMIT 1
                """, cancellationToken: ct));
        }

        // 3. Si aún no hay nada guardado en la BD
        if (string.IsNullOrWhiteSpace(fechaUsada))
        {
            return new PrecioCombustibleDiaResponse
            {
                Fecha = fechaSolicitada,
                FechaPrecio = null,
                Precios = new List<PrecioCombustibleItemDto>()
            };
        }

        var rows = (await conn.QueryAsync<PrecioRow>(new CommandDefinition("""
            SELECT fecha, combustible, precio_galon, minimo, maximo, grifos
            FROM precio_combustible_diario
            WHERE fecha = @Fecha
            """, new { Fecha = fechaUsada }, cancellationToken: ct))).ToList();

        var ordered = rows
            .OrderBy(r => Array.IndexOf(OrdenCombustibles, r.Combustible.ToLowerInvariant()) is var idx && idx >= 0 ? idx : 99)
            .Select(r => new PrecioCombustibleItemDto
            {
                Combustible = r.Combustible,
                PrecioGalon = Math.Round((decimal)r.PrecioGalon, 2, MidpointRounding.AwayFromZero),
                Minimo = Math.Round((decimal)r.Minimo, 2, MidpointRounding.AwayFromZero),
                Maximo = Math.Round((decimal)r.Maximo, 2, MidpointRounding.AwayFromZero),
                Grifos = r.Grifos
            })
            .ToList();

        return new PrecioCombustibleDiaResponse
        {
            Fecha = fechaSolicitada,
            FechaPrecio = fechaUsada,
            Precios = ordered
        };
    }

    public async Task<PrecioCombustibleRangoResponse> GetPreciosPorRangoAsync(
        string desde,
        string hasta,
        CancellationToken ct = default)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync(ct);

        var rows = (await conn.QueryAsync<PrecioRow>(new CommandDefinition("""
            SELECT fecha, combustible, precio_galon, minimo, maximo, grifos
            FROM precio_combustible_diario
            WHERE fecha >= @Desde AND fecha <= @Hasta
            ORDER BY fecha ASC
            """, new { Desde = desde, Hasta = hasta }, cancellationToken: ct))).ToList();

        var dias = rows
            .GroupBy(r => r.Fecha)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var dto = new PrecioCombustibleRangoDiaDto { Fecha = g.Key };
                foreach (var r in g)
                {
                    var val = Math.Round((decimal)r.PrecioGalon, 2, MidpointRounding.AwayFromZero);
                    switch (r.Combustible.ToLowerInvariant())
                    {
                        case "diesel":
                            dto.Diesel = val;
                            break;
                        case "regular":
                            dto.Regular = val;
                            break;
                        case "premium":
                            dto.Premium = val;
                            break;
                    }
                }
                return dto;
            })
            .ToList();

        return new PrecioCombustibleRangoResponse { Dias = dias };
    }

    private sealed class PrecioRow
    {
        public string Fecha { get; set; } = string.Empty;
        public string Combustible { get; set; } = string.Empty;
        public double PrecioGalon { get; set; }
        public double Minimo { get; set; }
        public double Maximo { get; set; }
        public int Grifos { get; set; }
    }
}
