namespace NutriTrack.Api.Services;

/// <summary>
/// Arbeitet die KI-Warteschlange im Hintergrund ab - einen Auftrag nach dem anderen. Bewusst kein
/// Parallelismus: SQLite hat einen Schreiber, die Anbieter haben knappe Kontingente, und ein
/// Nutzer erfasst selten mehr als eine Mahlzeit gleichzeitig.
/// </summary>
public sealed class AiJobWorker(
    IServiceScopeFactory scopeFactory,
    AiJobSignal signal,
    ILogger<AiJobWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Ein Neustart (Deploy, autoheal) mitten in einem KI-Aufruf hinterlaesst "Processing".
        // Ohne dieses Zuruecksetzen bliebe der Auftrag fuer immer haengen.
        try
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AiJobProcessor>().ResetStuckAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Haengengebliebene KI-Auftraege liessen sich nicht zuruecksetzen.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                bool worked;
                do
                {
                    using var scope = scopeFactory.CreateScope();
                    worked = await scope.ServiceProvider.GetRequiredService<AiJobProcessor>()
                        .ProcessNextAsync(stoppingToken);
                } while (worked && !stoppingToken.IsCancellationRequested);

                await signal.WaitAsync(Tick, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Der Worker darf nie sterben: ein Fehler hier (etwa die Datenbank kurz gesperrt)
                // wuerde sonst jede kuenftige Eingabe still liegen lassen.
                logger.LogError(ex, "KI-Worker: unerwarteter Fehler, naechster Versuch im naechsten Takt.");
                try { await Task.Delay(Tick, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
