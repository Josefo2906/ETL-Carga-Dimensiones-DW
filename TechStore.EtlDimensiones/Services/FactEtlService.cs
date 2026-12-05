using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Data.SqlClient;

namespace TechStore.EtlDimensiones.Services;

public class FactEtlService
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<FactEtlService> _logger;

    public FactEtlService(
        IConfiguration config,
        IHttpClientFactory httpClientFactory,
        ILogger<FactEtlService> logger)
    {
        _config = config;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public async Task EjecutarCargaFactsAsync(CancellationToken ct)
    {
        var swTotal = Stopwatch.StartNew();
        _logger.LogInformation("=== INICIANDO PROCESO ETL DE CARGA DE FACTS (DW_TechStore) ===");

        // Ajusta los nombres de ConnectionStrings si en tu appsettings.json tienen otro nombre
        string oltpConnStr = _config.GetConnectionString("OrigenOltp")
            ?? _config.GetConnectionString("BD_TechStore_OLTP")
            ?? throw new InvalidOperationException("No se encontró la cadena de conexión OLTP en appsettings.json.");

        string dwConnStr = _config.GetConnectionString("DestinoDw")
            ?? _config.GetConnectionString("DW_TechStore")
            ?? throw new InvalidOperationException("No se encontró la cadena de conexión DW en appsettings.json.");

        // 1. EXTRACCIÓN CONCURRENTE (E) desde CSV, SQL OLTP y DummyJSON API
        var tareaCsv = ExtraerFactsCsvAsync(ct);
        var tareaSql = ExtraerFactsSqlAsync(oltpConnStr, ct);
        var tareaApi = ExtraerFactsApiAsync(ct);

        await Task.WhenAll(tareaCsv, tareaSql, tareaApi);

        var todosLosHechos = new List<FactStagingRow>();
        todosLosHechos.AddRange(tareaCsv.Result);
        todosLosHechos.AddRange(tareaSql.Result);
        todosLosHechos.AddRange(tareaApi.Result);

        // 2. TRANSFORMACIÓN (T): Conversión a DataTable para SqlBulkCopy
        DataTable dtStaging = ConstruirDataTable(todosLosHechos);

        // 3. CARGA INCREMENTAL (L): Staging + sp_Cargar_Facts
        using var conn = new SqlConnection(dwConnStr);
        await conn.OpenAsync(ct);

        using (var cmdTruncate = new SqlCommand("TRUNCATE TABLE dbo.Staging_FactOpiniones;", conn))
        {
            await cmdTruncate.ExecuteNonQueryAsync(ct);
        }

        using (var bulk = new SqlBulkCopy(conn))
        {
            bulk.DestinationTableName = "dbo.Staging_FactOpiniones";
            bulk.ColumnMappings.Add("CodigoOpinionOrigen", "CodigoOpinionOrigen");
            bulk.ColumnMappings.Add("FechaKey", "FechaKey");
            bulk.ColumnMappings.Add("ProductoIdOrigen", "ProductoIdOrigen");
            bulk.ColumnMappings.Add("CodigoClienteOrigen", "CodigoClienteOrigen");
            bulk.ColumnMappings.Add("CodigoCanal", "CodigoCanal");
            bulk.ColumnMappings.Add("Calificacion", "Calificacion");
            bulk.ColumnMappings.Add("TextoComentario", "TextoComentario");

            await bulk.WriteToServerAsync(dtStaging, ct);
        }

        using var cmdSp = new SqlCommand("dbo.sp_Cargar_Facts", conn)
        {
            CommandType = CommandType.StoredProcedure
        };

        using var reader = await cmdSp.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            int nuevas = reader.GetInt32(0);
            int cargadas = reader.GetInt32(1);
            int rechazadas = reader.GetInt32(2);

            swTotal.Stop();
            _logger.LogInformation(
                "[CARGA DW -> FactOpiniones] Nuevas en origen: {Nuevas}, Cargadas: {Cargadas}, Rechazadas: {Rechazadas} en {Ms} ms.",
                nuevas, cargadas, rechazadas, swTotal.ElapsedMilliseconds);

            if (rechazadas > 0)
            {
                _logger.LogWarning(
                    "Se rechazaron {Rechazadas} opiniones porque ya existían o no coincidieron con las dimensiones.",
                    rechazadas);
            }
        }
    }

    // =========================================================================
    // EXTRACTOR 1: CSV (Data/encuestas_posventa.csv)
    // =========================================================================
    private async Task<List<FactStagingRow>> ExtraerFactsCsvAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var lista = new List<FactStagingRow>();
        string rutaCsv = Path.Combine(AppContext.BaseDirectory, "Data", "encuestas_posventa.csv");

        if (!File.Exists(rutaCsv))
            rutaCsv = Path.Combine(Directory.GetCurrentDirectory(), "Data", "encuestas_posventa.csv");

        var csvConfig = new CsvConfiguration(CultureInfo.InvariantCulture)
        {
            HasHeaderRecord = true,
            MissingFieldFound = null,
            HeaderValidated = null,
            BadDataFound = null
        };

        using var reader = new StreamReader(rutaCsv);
        using var csv = new CsvReader(reader, csvConfig);

        await csv.ReadAsync();
        csv.ReadHeader();

        int index = 1;
        while (await csv.ReadAsync())
        {
            ct.ThrowIfCancellationRequested();

            string idEncuesta = (csv.GetField("CodigoEncuesta") ?? index.ToString()).Trim();
            string codigoCliente = (csv.GetField("CodigoCliente") ?? "").Trim();
            int productoId = 0; // El CSV no tiene ProductoId, usa el producto general (0)
            decimal calificacion = csv.TryGetField<decimal>("Calificacion", out var cal) ? cal : 0;
            string comentario = (csv.GetField("Comentario") ?? "").Trim();
            DateTime fecha = csv.TryGetField<DateTime>("FechaEncuesta", out var f) ? f : DateTime.Now;

            // Filtro de calidad: solo calificaciones válidas entre 1 y 5
            if (calificacion < 1 || calificacion > 5 || string.IsNullOrWhiteSpace(codigoCliente))
                continue;

            lista.Add(new FactStagingRow
            {
                CodigoOpinionOrigen = $"CSV-{idEncuesta}",
                FechaKey = int.Parse(fecha.ToString("yyyyMMdd")),
                ProductoIdOrigen = productoId,
                CodigoClienteOrigen = codigoCliente,
                CodigoCanal = "CSV_ENCUESTA",
                Calificacion = calificacion,
                TextoComentario = comentario
            });
        }

        sw.Stop();
        _logger.LogInformation("[EXTRACTOR FACTS CSV] {Count} encuestas válidas extraídas en {Ms} ms.", lista.Count, sw.ElapsedMilliseconds);
        return lista;
    }

    // =========================================================================
    // EXTRACTOR 2: SQL SERVER OLTP (BD_TechStore_OLTP.ResenasProductos)
    // =========================================================================
    private async Task<List<FactStagingRow>> ExtraerFactsSqlAsync(string oltpConnStr, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var lista = new List<FactStagingRow>();

        using var conn = new SqlConnection(oltpConnStr);
        await conn.OpenAsync(ct);

        // Ajusta los nombres de columnas de tu tabla ResenasProductos si es necesario
        const string query = @"
            SELECT 
                ResenaId,
                CodigoCliente,
                ProductoId,
                Puntuacion,
                DetalleResena,
                FechaResena
            FROM dbo.ResenasProductos;";

        using var cmd = new SqlCommand(query, conn);
        using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            int idResena = Convert.ToInt32(reader["ResenaId"]);
            string codigoCliente = reader["CodigoCliente"].ToString()!.Trim();
            int productoId = Convert.ToInt32(reader["ProductoId"]);
            decimal calificacion = Convert.ToDecimal(reader["Puntuacion"]);
            string comentario = reader["DetalleResena"]?.ToString()?.Trim() ?? string.Empty;
            DateTime fecha = Convert.ToDateTime(reader["FechaResena"]);

            if (calificacion < 1 || calificacion > 5)
                continue;

            lista.Add(new FactStagingRow
            {
                CodigoOpinionOrigen = $"SQL-{idResena}",
                FechaKey = int.Parse(fecha.ToString("yyyyMMdd")),
                ProductoIdOrigen = productoId,
                CodigoClienteOrigen = codigoCliente,
                CodigoCanal = "SQL_RESENA",
                Calificacion = calificacion,
                TextoComentario = comentario
            });
        }

        sw.Stop();
        _logger.LogInformation("[EXTRACTOR FACTS SQL] {Count} reseñas extraídas en {Ms} ms.", lista.Count, sw.ElapsedMilliseconds);
        return lista;
    }

    // =========================================================================
    // EXTRACTOR 3: API REST (DummyJSON Comments)
    // =========================================================================
    private async Task<List<FactStagingRow>> ExtraerFactsApiAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var lista = new List<FactStagingRow>();

        var client = _httpClientFactory.CreateClient("DummyJsonClient");
        var response = await client.GetFromJsonAsync<DummyJsonCommentsResponse>(
            "https://dummyjson.com/comments?limit=50", ct);

        int fechaHoyKey = int.Parse(DateTime.Now.ToString("yyyyMMdd"));

        if (response?.Comments != null)
        {
            foreach (var item in response.Comments)
            {
                if (item.User == null || string.IsNullOrWhiteSpace(item.Body))
                    continue;

                lista.Add(new FactStagingRow
                {
                    CodigoOpinionOrigen = $"API-{item.Id}",
                    FechaKey = fechaHoyKey,
                    ProductoIdOrigen = 0, // Producto comodín 'General / Sin Producto Específico'
                    CodigoClienteOrigen = $"API-{item.User.Id}",
                    CodigoCanal = "API_COMENTARIO",
                    Calificacion = null, // Los comentarios sociales/externos no tienen rating numérico
                    TextoComentario = item.Body.Trim()
                });
            }
        }

        sw.Stop();
        _logger.LogInformation("[EXTRACTOR FACTS API] {Count} comentarios extraídos en {Ms} ms.", lista.Count, sw.ElapsedMilliseconds);
        return lista;
    }

    // =========================================================================
    // CONSTRUCCIÓN DEL DATATABLE PARA SQLBULKCOPY
    // =========================================================================
    private static DataTable ConstruirDataTable(List<FactStagingRow> filas)
    {
        var dt = new DataTable();
        dt.Columns.Add("CodigoOpinionOrigen", typeof(string));
        dt.Columns.Add("FechaKey", typeof(int));
        dt.Columns.Add("ProductoIdOrigen", typeof(int));
        dt.Columns.Add("CodigoClienteOrigen", typeof(string));
        dt.Columns.Add("CodigoCanal", typeof(string));
        dt.Columns.Add("Calificacion", typeof(decimal));
        dt.Columns.Add("TextoComentario", typeof(string));

        foreach (var f in filas)
        {
            dt.Rows.Add(
                f.CodigoOpinionOrigen,
                f.FechaKey,
                f.ProductoIdOrigen,
                f.CodigoClienteOrigen,
                f.CodigoCanal,
                f.Calificacion.HasValue ? f.Calificacion.Value : DBNull.Value,
                string.IsNullOrEmpty(f.TextoComentario) ? DBNull.Value : f.TextoComentario
            );
        }

        return dt;
    }

    // DTOs internos para evitar dependencias externas
    private sealed class FactStagingRow
    {
        public string CodigoOpinionOrigen { get; set; } = string.Empty;
        public int FechaKey { get; set; }
        public int ProductoIdOrigen { get; set; }
        public string CodigoClienteOrigen { get; set; } = string.Empty;
        public string CodigoCanal { get; set; } = string.Empty;
        public decimal? Calificacion { get; set; }
        public string? TextoComentario { get; set; }
    }

    private sealed class DummyJsonCommentsResponse
    {
        public List<DummyCommentDto> Comments { get; set; } = new();
    }

    private sealed class DummyCommentDto
    {
        public int Id { get; set; }
        public string Body { get; set; } = string.Empty;
        public DummyUserDto? User { get; set; }
    }

    private sealed class DummyUserDto
    {
        public int Id { get; set; }
    }
}