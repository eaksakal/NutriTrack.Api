namespace NutriTrack.Api.Services;

/// <summary>
/// Weckt den Worker, sobald ein Auftrag eingereiht wird. Ohne das liefe ein neuer Auftrag erst
/// beim naechsten Takt (15 s) los - mit offener App sieht der Nutzer dann unnoetig lange
/// "wird ausgewertet".
/// </summary>
public sealed class AiJobSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        // Hoechstens ein ausstehendes Signal: zehn Auftraege in Folge wecken den Worker einmal,
        // der dann ohnehin alle faelligen abarbeitet.
        try { _signal.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <returns>true, wenn geweckt; false, wenn die Wartezeit ablief.</returns>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
