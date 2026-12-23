using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpSecBar.Core;

namespace OpSecBar.Services;

public enum UpdateState { Idle, Checking, UpToDate, Available, Downloading, Ready, Failed }

/// <summary>
/// Aggiornamento automatico dalle release di GitHub.
/// A ogni avvio controlla l'ultima release pubblicata (o, con le pre-release attive, la più recente in assoluto,
/// build di prova "b20261112" comprese); se è più recente della versione in esecuzione scarica lo zip,
/// ne verifica l'impronta SHA-256 e la firma (vedi <see cref="UpdateSignature"/>), lo estrae e sostituisce i file dopo
/// l'uscita dell'app, che poi viene riavviata. La taskbar di Windows viene ripristinata durante il cambio, come in una
/// normale uscita.
/// </summary>
public sealed class UpdateService
{
    public const string Repository = "Bebbesi/opsecbar";
    /// <summary>Secondo repository: si guarda qui solo se il primo non ha un aggiornamento da proporre.</summary>
    public const string FallbackRepository = "Bebbesi/opentaskbar";
    private static readonly string[] AllowedDownloadPrefixes =
    {
        "https://github.com/" + Repository + "/releases/download/",
        "https://github.com/" + FallbackRepository + "/releases/download/"
    };

    private static readonly HttpClient Http = CreateClient();
    private string? _downloadUrl, _signatureUrl, _expectedSha256, _stagedDir;
    private bool _busy;

    public UpdateState State { get; private set; } = UpdateState.Idle;
    public Version CurrentVersion { get; } = Normalize(typeof(UpdateService).Assembly.GetName().Version ?? new Version(1, 0, 0));
    /// <summary>Tag della build di prova in esecuzione ("b20261112", "b20261112-2"); null per una release normale.</summary>
    public string? CurrentBuild { get; } = ReadBuildTag(typeof(UpdateService).Assembly);
    /// <summary>Tag GitHub della versione in esecuzione.</summary>
    public string CurrentTag => CurrentBuild ?? "v" + CurrentVersion.ToString(3);
    /// <summary>Versione in esecuzione da mostrare: "1.1.3" oppure "1.1.3 (b20261112)".</summary>
    public string CurrentLabel => CurrentBuild == null ? CurrentVersion.ToString(3) : $"{CurrentVersion.ToString(3)} ({CurrentBuild})";

    /// <summary>Tag della release trovata dall'ultimo controllo.</summary>
    public string? LatestTag { get; private set; }
    public string LatestLabel => LatestTag == null ? "" : Display(LatestTag);
    /// <summary>La release trovata è una build di prova o è segnata come pre-release su GitHub.</summary>
    public bool LatestIsPrerelease { get; private set; }
    /// <summary>Si lascia la build di prova installata per tornare a una release normale.</summary>
    public bool LeavingPrerelease => CurrentBuild != null && LatestTag != null && !LatestIsPrerelease;
    public string? Error { get; private set; }
    /// <summary>L'errore riguarda lo scaricamento o l'installazione della release trovata, non la ricerca.</summary>
    public bool FailedInstalling { get; private set; }

    /// <summary>
    /// Appunto lasciato prima di installare: versione in esecuzione e versione in arrivo, una per riga. Se all'avvio
    /// successivo gira ancora la stessa versione, i file non sono stati sostituiti.
    /// </summary>
    private static string AttemptFile => Path.Combine(AppPaths.DataDir, "update.attempt");
    /// <summary>Tag della release che questa versione ha già provato a installare senza riuscirci; null se non ce n'è.</summary>
    public string? FailedTag { get; }
    /// <summary>La release trovata è quella che non si è installata: la si riprova solo se lo chiede l'utente.</summary>
    public bool LatestFailedBefore => LatestTag != null && LatestTag.Equals(FailedTag, StringComparison.OrdinalIgnoreCase);

    public UpdateService() => FailedTag = ReadFailedAttempt();

    private string? ReadFailedAttempt()
    {
        try
        {
            if (!File.Exists(AttemptFile)) return null;
            string[] lines = File.ReadAllLines(AttemptFile);
            if (lines.Length >= 2 && lines[0].Equals(CurrentTag, StringComparison.OrdinalIgnoreCase)) return lines[1];
            File.Delete(AttemptFile); // gira un'altra versione: l'installazione è riuscita
        }
        catch (Exception ex) { Log.Warn("Esito dell'ultimo aggiornamento: " + ex.Message); }
        return null;
    }

    /// <summary>Sollevato (su un thread qualsiasi) quando cambia lo stato.</summary>
    public event Action? Changed;

    /// <summary>Le build di sviluppo (cartella bin) non si aggiornano da sole.</summary>
    public static bool CanSelfUpdate
    {
        get
        {
            string dir = AppContext.BaseDirectory;
            return !dir.Contains("\\bin\\Debug", StringComparison.OrdinalIgnoreCase) &&
                   !dir.Contains("\\bin\\Release", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OpSecBar-Updater");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>Tag di una build di prova: "b" + anno, mese, giorno, con "-2", "-3"... se ce n'è più di una nello stesso giorno.</summary>
    private static readonly Regex BuildTagPattern = new(@"^b\d{8}(-\d+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsBuildTag(string? tag) => tag != null && BuildTagPattern.IsMatch(tag);

    /// <summary>Numero di una release normale ("v1.2.0" → 1.2.0); null per le build di prova e i tag non riconosciuti.</summary>
    private static Version? ParseStable(string? tag)
    {
        string s = (tag ?? "").Trim().TrimStart('v', 'V');
        return !s.Contains('-') && Version.TryParse(s, out Version? v) ? Normalize(v) : null;
    }

    /// <summary>
    /// Tag della build di prova in esecuzione (null per una release normale). La pipeline di rilascio lo scrive
    /// nell'InformationalVersion, es. "1.1.3-b20261112" (+ l'eventuale "+commit" aggiunto dall'SDK).
    /// </summary>
    private static string? ReadBuildTag(Assembly assembly)
    {
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (info == null) return null;
        int plus = info.IndexOf('+');
        if (plus >= 0) info = info[..plus];
        int dash = info.IndexOf('-');
        string label = dash >= 0 ? info[(dash + 1)..] : "";
        return IsBuildTag(label) ? label.ToLowerInvariant() : null;
    }

    private static DateTimeOffset PublishedAt(JsonElement release)
    {
        foreach (string key in new[] { "published_at", "created_at" })
            if (release.TryGetProperty(key, out JsonElement d) && d.ValueKind == JsonValueKind.String && d.TryGetDateTimeOffset(out DateTimeOffset when))
                return when;
        return DateTimeOffset.MinValue;
    }

    private void SetLatest(string tag, JsonElement release)
    {
        LatestTag = tag;
        LatestIsPrerelease = IsBuildTag(tag) || (release.TryGetProperty("prerelease", out JsonElement pre) && pre.ValueKind == JsonValueKind.True);
    }

    private static string Display(string tag) => ParseStable(tag)?.ToString(3) ?? tag;

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private void Set(UpdateState state, string? error = null)
    {
        State = state;
        Error = error;
        Changed?.Invoke();
    }

    private sealed record Release(string Repo, JsonElement Json, string Tag, DateTimeOffset Date);

    /// <summary>
    /// Release pubblicate di un repository, dalla più recente: tutte, oppure solo l'ultima release normale.
    /// Lista vuota se non ce ne sono; null (con il motivo) se il controllo non è riuscito.
    /// </summary>
    private static async Task<(List<Release>? Releases, string? Error)> FetchAsync(string repo, bool all)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            string url = "https://api.github.com/repos/" + repo + (all ? "/releases?per_page=100" : "/releases/latest");
            using HttpResponseMessage response = await Http.GetAsync(url, cts.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return (new List<Release>(), null); // nessuna release pubblicata
            response.EnsureSuccessStatusCode();

            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cts.Token));
            IEnumerable<JsonElement> items = all ? doc.RootElement.EnumerateArray() : new[] { doc.RootElement };
            // Le build di prova (b20261112) non hanno un numero di versione: release e build si ordinano per data.
            List<Release> releases = items
                .Where(r => !(r.TryGetProperty("draft", out JsonElement d) && d.ValueKind == JsonValueKind.True))
                .Select(r => new Release(repo, r.Clone(), r.GetProperty("tag_name").GetString() ?? "", PublishedAt(r)))
                .Where(r => r.Tag.Length > 0)
                .OrderByDescending(r => r.Date)
                .ToList();
            return (releases, null);
        }
        catch (Exception ex)
        {
            Log.Warn($"Controllo aggiornamenti ({repo}): {ex.Message}");
            return (null, ex is TaskCanceledException ? "The update server did not respond." : ex.Message);
        }
    }

    private bool IsCurrent(Release r) => r.Tag.Equals(CurrentTag, StringComparison.OrdinalIgnoreCase);

    private static bool IsOurs(string url) => AllowedDownloadPrefixes.Any(p => url.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Controlla l'ultima release su <see cref="Repository"/> e, se lì non c'è un aggiornamento, su
    /// <see cref="FallbackRepository"/>. Con <paramref name="install"/> scarica e prepara subito l'aggiornamento.
    /// </summary>
    /// <param name="includePrereleases">
    /// Considera anche le build di prova: vale la release pubblicata più di recente, qualunque sia. Senza, vale l'ultima
    /// release; chi ha una build di prova installata torna a quella, anche se è più vecchia.
    /// </param>
    /// <returns>True se un aggiornamento è pronto per essere applicato (chiamare <see cref="ApplyAndRestart"/>).</returns>
    public async Task<bool> CheckAsync(bool install, bool includePrereleases = false)
    {
        if (_busy) return false;
        _busy = true;
        FailedInstalling = false;
        try
        {
            Set(UpdateState.Checking);
            (List<Release>? primaryResult, string? primaryError) = await FetchAsync(Repository, includePrereleases);
            List<Release> primary = primaryResult ?? new List<Release>();
            List<Release> fallback = new();
            Release? pick = null, shown = primary.FirstOrDefault();

            if (includePrereleases)
            {
                Release? mine = primary.Find(IsCurrent);
                if (mine != null && primary[0].Date > mine.Date) pick = primary[0];
                else
                {
                    fallback = (await FetchAsync(FallbackRepository, true)).Releases ?? fallback;
                    // Tra i due repository ci si sposta solo verso una release pubblicata dopo quella installata:
                    // così nessuno dei due riporta indietro a una versione che l'altro ha già superato.
                    DateTimeOffset? installed = (mine ?? fallback.Find(IsCurrent))?.Date;
                    // La versione installata non è (più) su GitHub. Una release più avanti di tutte quelle pubblicate
                    // (build locale) resta dov'è; altrimenti si passa alla più recente. Se il primo repository non ha
                    // risposto non si sa abbastanza per decidere, e si resta dove si è.
                    Version? newestStable = primary.Concat(fallback).Select(r => ParseStable(r.Tag)).Where(v => v != null).Max();
                    bool unknownIsOlder = primaryError == null && (CurrentBuild != null || newestStable == null || CurrentVersion <= newestStable);
                    bool Newer(Release r) => !IsCurrent(r) && (installed is DateTimeOffset date ? r.Date > date : unknownIsOlder);

                    if (primary.Count > 0 && Newer(primary[0])) pick = primary[0];
                    else if (fallback.Count > 0 && Newer(fallback[0])) pick = fallback[0];
                    shown ??= fallback.FirstOrDefault();
                }
            }
            else
            {
                if (shown != null && ParseStable(shown.Tag) == null)
                {
                    primaryError = $"Unrecognized release tag '{shown.Tag}'.";
                    shown = null;
                }
                // Da una build di prova si torna all'ultima release, anche se ha un numero di versione più basso.
                if (shown != null && (CurrentBuild != null || ParseStable(shown.Tag) > CurrentVersion)) pick = shown;
                else
                {
                    fallback = (await FetchAsync(FallbackRepository, false)).Releases ?? fallback;
                    Release? other = fallback.FirstOrDefault(r => ParseStable(r.Tag) != null);
                    if (other != null && (ParseStable(other.Tag) > CurrentVersion || (CurrentBuild != null && primaryError == null))) pick = other;
                    shown ??= other;
                }
            }

            shown = pick ?? shown;
            if (shown != null) SetLatest(shown.Tag, shown.Json);
            if (pick == null)
            {
                if (primaryError != null) Set(UpdateState.Failed, primaryError);
                else Set(UpdateState.UpToDate);
                return false;
            }

            _downloadUrl = _signatureUrl = _expectedSha256 = null;
            if (pick.Json.TryGetProperty("assets", out JsonElement assets))
            {
                string package = "";
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string name = asset.GetProperty("name").GetString() ?? "";
                    string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                    if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !IsOurs(url)) continue;
                    package = name;
                    _downloadUrl = url;
                    _expectedSha256 = asset.TryGetProperty("digest", out JsonElement digest) && digest.GetString() is string d && d.StartsWith("sha256:")
                        ? d["sha256:".Length..] : null;
                    if (name.Contains("win-x64", StringComparison.OrdinalIgnoreCase)) break;
                }
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string url = asset.GetProperty("browser_download_url").GetString() ?? "";
                    if (asset.GetProperty("name").GetString() == package + UpdateSignature.Extension && IsOurs(url)) _signatureUrl = url;
                }
            }

            if (_downloadUrl == null)
            {
                Set(UpdateState.Failed, $"Release {LatestLabel} has no downloadable package.");
                return false;
            }

            Log.Info($"Aggiornamento disponibile: {CurrentLabel} -> {LatestLabel}{(LatestIsPrerelease ? " (pre-release)" : "")} da {pick.Repo}");
            Set(UpdateState.Available);
            if (!install) return false;
            // I file erano rimasti quelli vecchi: riprovarci a ogni avvio vorrebbe dire riscaricare il pacchetto e
            // riavviare la barra all'infinito. Dalle Impostazioni la si può sempre reinstallare a mano.
            if (LatestFailedBefore)
            {
                Log.Warn($"L'installazione di {LatestLabel} non è riuscita la volta scorsa: non la riprovo da solo");
                return false;
            }
            return await DownloadCoreAsync();
        }
        catch (Exception ex)
        {
            Log.Warn("Controllo aggiornamenti: " + ex.Message);
            Set(UpdateState.Failed, ex is TaskCanceledException ? "The update server did not respond." : ex.Message);
            return false;
        }
        finally { _busy = false; }
    }

    /// <summary>Scarica l'aggiornamento già trovato da <see cref="CheckAsync"/>.</summary>
    public async Task<bool> DownloadAsync()
    {
        if (_busy || State != UpdateState.Available) return false;
        _busy = true;
        try { return await DownloadCoreAsync(); }
        catch (Exception ex)
        {
            Log.Warn("Download aggiornamento: " + ex.Message);
            Set(UpdateState.Failed, ex.Message);
            return false;
        }
        finally { _busy = false; }
    }

    private async Task<bool> DownloadCoreAsync()
    {
        FailedInstalling = true; // da qui in poi un errore riguarda l'installazione
        if (!CanSelfUpdate)
        {
            Set(UpdateState.Failed, "Development builds are not updated automatically.");
            return false;
        }
        // Prima di scaricare 75 MB e di chiudere la barra: se i file non si possono sostituire è inutile provarci.
        if (!InstallFolderIsWritable())
        {
            Set(UpdateState.Failed, "Open TaskBar isn't allowed to change the files in its own folder. Install the new version with OpSecBar-Setup.exe instead.");
            return false;
        }
        if (UpdateSignature.Required && _signatureUrl == null)
        {
            Set(UpdateState.Failed, "This version hasn't been signed by the Open TaskBar team.");
            return false;
        }

        Set(UpdateState.Downloading);
        string updateRoot = Path.Combine(AppPaths.DataDir, "update");
        try { if (Directory.Exists(updateRoot)) Directory.Delete(updateRoot, true); } catch { }
        Directory.CreateDirectory(updateRoot);

        string zipPath = Path.Combine(updateRoot, $"OpSecBar-{LatestLabel}.zip");
        await using (Stream source = await Http.GetStreamAsync(_downloadUrl))
        await using (FileStream target = File.Create(zipPath))
            await source.CopyToAsync(target);

        string sha256;
        await using (FileStream file = File.OpenRead(zipPath))
            sha256 = Convert.ToHexString(await SHA256.HashDataAsync(file));
        // Senza l'impronta di GitHub solo la firma può garantire per il pacchetto.
        if (_expectedSha256 == null ? !UpdateSignature.Required : !sha256.Equals(_expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            Set(UpdateState.Failed, "The downloaded package failed its integrity check.");
            return false;
        }
        // L'impronta arriva da GitHub insieme al pacchetto: dice che il download è integro, non chi l'ha pubblicato.
        if (UpdateSignature.Required && !UpdateSignature.IsValid(LatestTag!, sha256, await Http.GetStringAsync(_signatureUrl)))
        {
            Log.Error($"Firma non valida per l'aggiornamento {LatestLabel}");
            Set(UpdateState.Failed, "The downloaded package isn't signed by the Open TaskBar team, so it was not installed.");
            return false;
        }

        string extractDir = Path.Combine(updateRoot, "files");
        ZipFile.ExtractToDirectory(zipPath, extractDir, true);
        // Lo zip può avere i file alla radice o dentro una cartella: si cerca dove sta l'eseguibile.
        string? exe = Directory.EnumerateFiles(extractDir, "OpSecBar.exe", SearchOption.AllDirectories).FirstOrDefault();
        if (exe == null)
        {
            Set(UpdateState.Failed, "The downloaded package does not contain OpSecBar.exe.");
            return false;
        }

        _stagedDir = Path.GetDirectoryName(exe)!;
        Set(UpdateState.Ready);
        return true;
    }

    /// <summary>L'app può sostituire i propri file? Si prova a crearne uno: i soli permessi della cartella non dicono tutto.</summary>
    private static bool InstallFolderIsWritable()
    {
        try
        {
            string probe = Path.Combine(AppContext.BaseDirectory, $"update-{Guid.NewGuid():N}.tmp");
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("Cartella del programma non scrivibile: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Script che sostituisce i file a barra chiusa e la riavvia, riuscita o no la copia. È sempre lo stesso e in puro
    /// ASCII: cartelle e processi gli arrivano come variabili d'ambiente, perché cmd.exe non legge i .cmd in UTF-8 e
    /// scritte qui dentro le lettere accentate (es. C:\Users\Nicolò) diventerebbero un'altra cartella.
    /// </summary>
    private const string InstallScript = """
        @echo off
        rem Written by Open TaskBar: waits for the app to exit, replaces its files, starts it again.
        rem Keep this plain ASCII: the BAR_ values come from the app as environment variables.
        setlocal
        set "SYS=%SystemRoot%\System32"
        set "RESULT="
        set /a TRIES=0

        :wait
        set "RUNNING="
        for %%p in (%BAR_PIDS%) do "%SYS%\tasklist.exe" /fi "pid eq %%p" /fi "imagename eq OpSecBar.exe" 2>nul | "%SYS%\find.exe" /i "OpSecBar.exe" >nul && set "RUNNING=1"
        if not defined RUNNING goto copy
        set /a TRIES+=1
        if %TRIES% equ 30 for %%p in (%BAR_PIDS%) do "%SYS%\taskkill.exe" /pid %%p /f >nul 2>&1
        if %TRIES% geq 40 goto restart
        "%SYS%\timeout.exe" /t 1 /nobreak >nul
        goto wait

        :copy
        rem If the program cannot be written (read-only folder, copy in use by another Windows user), leave every file as it is.
        2>nul (>>"%BAR_INSTALL%\OpSecBar.exe" (call )) || goto restart
        "%SYS%\robocopy.exe" "%BAR_STAGED%" "%BAR_INSTALL%\." /E /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul
        if not errorlevel 8 set "RESULT=--updated"

        :restart
        endlocal & set "BAR_SCRIPT=" & set "BAR_PIDS=" & set "BAR_STAGED=" & set "BAR_INSTALL=" & start "" "%BAR_INSTALL%\OpSecBar.exe" %RESULT%

        """;

    /// <summary>
    /// Avvia lo script che attende la chiusura di Open TaskBar, copia i nuovi file e lo riavvia.
    /// Il chiamante deve poi chiudere l'app (uscita normale, che ripristina la taskbar di Windows).
    /// </summary>
    public bool ApplyAndRestart()
    {
        if (State != UpdateState.Ready || _stagedDir == null) return false;
        try
        {
            string script = Path.Combine(AppPaths.DataDir, "update", "apply-update.cmd");
            File.WriteAllText(script, InstallScript.ReplaceLineEndings("\r\n"), Encoding.ASCII);

            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /s /c \"\"%BAR_SCRIPT%\"\"")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath()
            };
            start.Environment["BAR_SCRIPT"] = script;
            // Anche il watchdog tiene aperti i file dell'app, e si chiude subito dopo di lei.
            start.Environment["BAR_PIDS"] = $"{Environment.ProcessId} {TaskbarGuard.WatchdogPid}";
            start.Environment["BAR_STAGED"] = _stagedDir;
            start.Environment["BAR_INSTALL"] = AppContext.BaseDirectory.TrimEnd('\\');

            File.WriteAllLines(AttemptFile, new[] { CurrentTag, LatestTag! });
            Process.Start(start);
            Log.Info($"Installazione aggiornamento {LatestLabel} avviata");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Avvio installazione aggiornamento", ex);
            Set(UpdateState.Failed, ex.Message);
            return false;
        }
    }
}
