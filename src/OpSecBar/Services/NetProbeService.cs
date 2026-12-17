using System.Net.Http;
using System.Net.NetworkInformation;
using OpSecBar.Core;

namespace OpSecBar.Services;

/// <summary>
/// Sonde di rete condivise da tutte le barre: IP pubblico e ping. Il risultato è in cache, così più widget (o più
/// monitor) non moltiplicano le richieste. Nessuna sonda parte finché un widget corrispondente non è sulla barra.
/// </summary>
public static class NetProbe
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static readonly object Gate = new();

    private static readonly TimeSpan IpEvery = TimeSpan.FromMinutes(5), IpRetry = TimeSpan.FromSeconds(20), PingEvery = TimeSpan.FromSeconds(5);
    private const int PingTimeoutMs = 2000, HistorySize = 10;

    // ---- IP pubblico ---------------------------------------------------------------------------

    private static string? _ip;
    private static DateTime _ipAt = DateTime.MinValue;
    private static Task? _ipTask;

    /// <summary>Ultimo IP pubblico noto (null finché non è arrivato).</summary>
    public static string? PublicIp => _ip;

    /// <summary>Aggiorna l'IP se è vecchio (o subito con <paramref name="force"/>); chi chiama attende e rilegge <see cref="PublicIp"/>.</summary>
    public static Task RefreshIpAsync(bool force = false)
    {
        lock (Gate)
        {
            if (_ipTask is { IsCompleted: false }) return _ipTask;
            TimeSpan age = DateTime.UtcNow - _ipAt;
            if (!force && age < (_ip != null ? IpEvery : IpRetry)) return Task.CompletedTask;
            return _ipTask = Task.Run(FetchIpAsync);
        }
    }

    private static async Task FetchIpAsync()
    {
        try
        {
            string text = (await Http.GetStringAsync("https://api.ipify.org")).Trim();
            if (System.Net.IPAddress.TryParse(text, out System.Net.IPAddress? address)) _ip = address.ToString();
            else _ip = null;
        }
        catch (Exception ex)
        {
            Log.Warn("IP pubblico: " + ex.Message);
            _ip = null; // offline: meglio "–" che un IP vecchio e magari sbagliato
        }
        finally { _ipAt = DateTime.UtcNow; }
    }

    // ---- Ping ----------------------------------------------------------------------------------

    public sealed class PingResult
    {
        /// <summary>Ultime risposte in ms; -1 = nessuna risposta.</summary>
        public long[] History { get; init; } = Array.Empty<long>();
        public long Last => History.Length > 0 ? History[^1] : -1;
        public bool Known => History.Length > 0;
        public int Lost => History.Count(v => v < 0);
        public double? Average => History.Where(v => v >= 0).Select(v => (double)v).DefaultIfEmpty(-1).Average() is var a && a >= 0 ? a : null;
    }

    private sealed class PingState
    {
        public readonly Queue<long> History = new();
        public DateTime At = DateTime.MinValue;
        public Task? Running;
    }

    private static readonly Dictionary<string, PingState> Pings = new(StringComparer.OrdinalIgnoreCase);

    public static PingResult GetPing(string host)
    {
        lock (Gate) return Pings.TryGetValue(host.Trim(), out PingState? s) ? new PingResult { History = s.History.ToArray() } : new PingResult();
    }

    /// <summary>Un ping (al massimo uno ogni 5 secondi per host, qualunque sia il numero di widget).</summary>
    public static Task PingAsync(string host)
    {
        host = host.Trim();
        if (host.Length == 0 || host.Length > 253) return Task.CompletedTask;
        lock (Gate)
        {
            if (!Pings.TryGetValue(host, out PingState? state)) Pings[host] = state = new PingState();
            if (state.Running is { IsCompleted: false }) return state.Running;
            if (DateTime.UtcNow - state.At < PingEvery) return Task.CompletedTask;
            state.At = DateTime.UtcNow;
            return state.Running = Task.Run(() => PingOnceAsync(host, state));
        }
    }

    private static async Task PingOnceAsync(string host, PingState state)
    {
        long ms = -1;
        try
        {
            using var ping = new Ping();
            PingReply reply = await ping.SendPingAsync(host, PingTimeoutMs);
            if (reply.Status == IPStatus.Success) ms = reply.RoundtripTime;
        }
        catch (Exception) { } // host sconosciuto, rete assente: conta come mancata risposta
        lock (Gate)
        {
            state.History.Enqueue(ms);
            while (state.History.Count > HistorySize) state.History.Dequeue();
            state.At = DateTime.UtcNow;
        }
    }
}
