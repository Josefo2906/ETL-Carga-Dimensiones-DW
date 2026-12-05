using TechStore.EtlDimensiones.Services;

namespace TechStore.EtlDimensiones;

public class Worker : BackgroundService
{
    private readonly DimensionEtlService _dimensionEtlService;
    private readonly FactEtlService _factEtlService;
    private readonly ILogger<Worker> _logger;

    public Worker(
        DimensionEtlService dimensionEtlService,
        FactEtlService factEtlService,
        ILogger<Worker> logger)
    {
        _dimensionEtlService = dimensionEtlService;
        _factEtlService = factEtlService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 1. Primero se cargan las dimensiones (requisito para integridad referencial)
        await _dimensionEtlService.EjecutarCargaDimensionesAsync(stoppingToken);

        // 2. Luego se cargan los facts
        try
        {
            await _factEtlService.EjecutarCargaFactsAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Falló la carga de facts. Se reintentará en la próxima ejecución.");
        }

        _logger.LogInformation("Ejecución inicial finalizada. Presiona Ctrl+C para salir.");
    }
}