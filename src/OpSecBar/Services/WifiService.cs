using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;
using OpSecBar.Core;
using Windows.Devices.WiFi;
using Windows.Networking.Connectivity;
using Windows.Security.Credentials;

namespace OpSecBar.Services;

/// <summary>Che cosa serve per entrare in una rete: niente, una password o credenziali aziendali (802.1X).</summary>
public enum WifiSecurity { Open, Password, Enterprise }

/// <summary>
/// Una rete Wi-Fi visibile (il punto d'accesso col segnale migliore, se più d'uno ha lo stesso nome e la stessa
/// protezione). Il solo nome non basta: chiunque può crearne una aperta con il nome di quella di casa.
/// </summary>
public sealed class WifiNetwork
{
    public required string Ssid { get; init; }
    public required WifiSecurity Security { get; init; }
    /// <summary>Distingue le reti con lo stesso nome ma protezione diversa.</summary>
    public string Key => $"{Security} {Ssid}";
    /// <summary>Tacche di segnale, da 1 a 4.</summary>
    public int Bars { get; init; }
    public bool Secured => Security != WifiSecurity.Open;
    /// <summary>Servono credenziali che solo il pannello di Windows sa chiedere.</summary>
    public bool Enterprise => Security == WifiSecurity.Enterprise;
    public bool Connected { get; init; }
    /// <summary>Windows ne ha già il profilo (password salvata).</summary>
    public bool Saved { get; init; }
    /// <summary>Aperta, ma con il nome di una rete salvata che chiede la password: può essere un'imitazione.</summary>
    public bool Suspicious { get; init; }
    internal WiFiAvailableNetwork? Native { get; init; }
}

public enum WifiListState { Ok, NoAdapter, AccessDenied }

public enum WifiConnectOutcome { Connected, WrongPassword, NeedsPassword, TimedOut, Failed }

/// <summary>Elenco delle reti Wi-Fi e connessione, senza passare dal pannello di Windows (API Windows.Devices.WiFi).</summary>
public static class WifiService
{
    private static WiFiAdapter? _adapter;

    private static async Task<(WiFiAdapter? Adapter, WifiListState State)> AdapterAsync()
    {
        if (_adapter != null) return (_adapter, WifiListState.Ok);
        // Su Windows 11 recente l'elenco delle reti richiede che l'accesso alla posizione sia consentito.
        if (await WiFiAdapter.RequestAccessAsync() != WiFiAccessStatus.Allowed) return (null, WifiListState.AccessDenied);
        _adapter = (await WiFiAdapter.FindAllAdaptersAsync()).FirstOrDefault();
        return (_adapter, _adapter != null ? WifiListState.Ok : WifiListState.NoAdapter);
    }

    /// <param name="scan">True per chiedere alla scheda una nuova ricerca (qualche secondo); altrimenti l'ultimo elenco noto.</param>
    public static async Task<(WifiListState State, List<WifiNetwork> Networks)> ListAsync(bool scan)
    {
        var networks = new List<WifiNetwork>();
        try
        {
            (WiFiAdapter? adapter, WifiListState state) = await AdapterAsync();
            if (adapter == null) return (state, networks);

            if (scan)
            {
                try { await adapter.ScanAsync(); }
                catch (Exception ex) { Log.Warn("Ricerca reti Wi-Fi: " + ex.Message); }
            }

            (string? Ssid, WifiSecurity? Security) connected = await ConnectedNetworkAsync(adapter);
            HashSet<(string Ssid, WifiSecurity Security)> saved = SavedProfiles(adapter.NetworkAdapter.NetworkAdapterId);

            var groups = adapter.NetworkReport.AvailableNetworks.Where(n => !string.IsNullOrWhiteSpace(n.Ssid))
                .GroupBy(n => (n.Ssid, Security: SecurityOf(n.SecuritySettings))).ToList();
            foreach (var group in groups)
            {
                (string ssid, WifiSecurity security) = group.Key;
                WiFiAvailableNetwork best = group.OrderByDescending(n => n.NetworkRssiInDecibelMilliwatts).First();
                bool isSaved = saved.Contains(group.Key);
                networks.Add(new WifiNetwork
                {
                    Ssid = ssid,
                    Security = security,
                    Bars = Math.Clamp((int)best.SignalBars, 1, 4),
                    // Se il nome è unico basta quello: la protezione della connessione a volte non è nota.
                    Connected = ssid == connected.Ssid && (security == connected.Security || groups.Count(g => g.Key.Ssid == ssid) == 1),
                    Saved = isSaved,
                    Suspicious = security == WifiSecurity.Open && !isSaved && saved.Any(s => s.Ssid == ssid),
                    Native = best
                });
            }

            return (WifiListState.Ok, networks
                .OrderByDescending(n => n.Connected).ThenByDescending(n => n.Saved)
                .ThenByDescending(n => n.Native!.NetworkRssiInDecibelMilliwatts).ToList());
        }
        catch (UnauthorizedAccessException)
        {
            return (WifiListState.AccessDenied, networks);
        }
        catch (Exception ex)
        {
            Log.Warn("Elenco reti Wi-Fi: " + ex.Message);
            return (WifiListState.Ok, networks);
        }
    }

    private static async Task<(string? Ssid, WifiSecurity? Security)> ConnectedNetworkAsync(WiFiAdapter adapter)
    {
        try
        {
            ConnectionProfile? profile = await adapter.NetworkAdapter.GetConnectedProfileAsync();
            if (profile == null) return (null, null);
            string? ssid = null;
            WifiSecurity? security = null;
            try { ssid = profile.WlanConnectionProfileDetails?.GetConnectedSsid(); } catch { }
            try { security = SecurityOf(profile.NetworkSecuritySettings); } catch { }
            return (string.IsNullOrEmpty(ssid) ? profile.ProfileName : ssid, security);
        }
        catch { return (null, null); }
    }

    private static WifiSecurity SecurityOf(NetworkSecuritySettings settings) => settings.NetworkAuthenticationType switch
    {
        // Con la vecchia cifratura WEP l'autenticazione risulta "aperta", ma la password serve.
        NetworkAuthenticationType.Open80211 when settings.NetworkEncryptionType
            is NetworkEncryptionType.Wep or NetworkEncryptionType.Wep40 or NetworkEncryptionType.Wep104 => WifiSecurity.Password,
        // OWE cifra il traffico ma non chiede nulla: nemmeno questa dimostra di essere la rete che dice di essere.
        NetworkAuthenticationType.None or NetworkAuthenticationType.Open80211 or NetworkAuthenticationType.Owe => WifiSecurity.Open,
        // 13 = Wpa3Enterprise, più recente dell'SDK usato qui (Wpa3 è la sua variante a 192 bit).
        NetworkAuthenticationType.Wpa or NetworkAuthenticationType.Rsna or NetworkAuthenticationType.Wpa3 or (NetworkAuthenticationType)13 => WifiSecurity.Enterprise,
        _ => WifiSecurity.Password
    };

    /// <param name="password">Null per usare il profilo salvato (o una rete aperta).</param>
    public static async Task<WifiConnectOutcome> ConnectAsync(WifiNetwork network, string? password)
    {
        try
        {
            (WiFiAdapter? adapter, _) = await AdapterAsync();
            if (adapter == null || network.Native == null) return WifiConnectOutcome.Failed;

            // In una possibile imitazione si entra solo di persona: Windows non deve tornarci da solo.
            WiFiReconnectionKind reconnect = network.Suspicious ? WiFiReconnectionKind.Manual : WiFiReconnectionKind.Automatic;
            WiFiConnectionResult result = string.IsNullOrEmpty(password)
                ? await adapter.ConnectAsync(network.Native, reconnect)
                : await adapter.ConnectAsync(network.Native, reconnect, new PasswordCredential { Password = password });

            return result.ConnectionStatus switch
            {
                WiFiConnectionStatus.Success => WifiConnectOutcome.Connected,
                WiFiConnectionStatus.InvalidCredential => string.IsNullOrEmpty(password) ? WifiConnectOutcome.NeedsPassword : WifiConnectOutcome.WrongPassword,
                WiFiConnectionStatus.Timeout => WifiConnectOutcome.TimedOut,
                // Senza password su una rete protetta, qualunque rifiuto vuol dire che il profilo salvato non basta.
                _ => network.Secured && string.IsNullOrEmpty(password) ? WifiConnectOutcome.NeedsPassword : WifiConnectOutcome.Failed
            };
        }
        catch (Exception ex)
        {
            Log.Warn($"Connessione a {network.Ssid}: {ex.Message}");
            return WifiConnectOutcome.Failed;
        }
    }

    public static async Task DisconnectAsync()
    {
        try
        {
            (WiFiAdapter? adapter, _) = await AdapterAsync();
            adapter?.Disconnect();
        }
        catch (Exception ex) { Log.Warn("Disconnessione Wi-Fi: " + ex.Message); }
    }

    // ---- Profili salvati (wlanapi) -----------------------------------------------------------------
    // WinRT non dice quali reti hanno già un profilo: lo si chiede al servizio WLAN, in sola lettura.

    private static HashSet<(string Ssid, WifiSecurity Security)> SavedProfiles(Guid interfaceId)
    {
        var saved = new HashSet<(string, WifiSecurity)>();
        IntPtr client = IntPtr.Zero, list = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out client) != 0) return saved;
            if (WlanGetProfileList(client, ref interfaceId, IntPtr.Zero, out list) != 0 || list == IntPtr.Zero) return saved;

            // WLAN_PROFILE_INFO_LIST: numero di voci, indice, poi le voci (nome di 256 caratteri + flag).
            int count = Marshal.ReadInt32(list);
            const int entrySize = 256 * 2 + 4;
            for (int i = 0; i < count; i++)
            {
                string? name = Marshal.PtrToStringUni(list + 8 + i * entrySize);
                if (string.IsNullOrEmpty(name)) continue;
                uint flags = 0; // senza chiedere la password in chiaro
                if (WlanGetProfile(client, ref interfaceId, name, IntPtr.Zero, out IntPtr xml, ref flags, IntPtr.Zero) != 0) continue;
                try { saved.UnionWith(ReadProfile(Marshal.PtrToStringUni(xml)!)); }
                catch (Exception ex) { Log.Warn("Profilo Wi-Fi illeggibile: " + ex.Message); }
                finally { WlanFreeMemory(xml); }
            }
        }
        catch (Exception ex) { Log.Warn("Profili Wi-Fi salvati: " + ex.Message); }
        finally
        {
            if (list != IntPtr.Zero) WlanFreeMemory(list);
            if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero);
        }
        return saved;
    }

    /// <summary>
    /// Reti a cui si riferisce un profilo. Il nome del profilo non conta: Windows ne inventa un altro ("Casa 2") quando
    /// ne esiste già uno uguale. I byte del nome (hex) ci sono sempre, il testo solo se è leggibile.
    /// </summary>
    private static IEnumerable<(string Ssid, WifiSecurity Security)> ReadProfile(string xml)
    {
        XElement root = XElement.Parse(xml);
        IEnumerable<XElement> All(string name) => root.Descendants().Where(e => e.Name.LocalName == name);

        string auth = All("authentication").FirstOrDefault()?.Value.ToUpperInvariant() ?? "";
        string encryption = All("encryption").FirstOrDefault()?.Value.ToUpperInvariant() ?? "";
        WifiSecurity security = auth switch
        {
            "OPEN" when encryption != "WEP" => WifiSecurity.Open,
            "OWE" => WifiSecurity.Open,
            "WPA" or "WPA2" or "WPA3" or "WPA3ENT" or "WPA3ENT192" => WifiSecurity.Enterprise,
            _ => WifiSecurity.Password
        };
        foreach (XElement ssid in All("SSID"))
        {
            foreach (XElement e in ssid.Elements())
            {
                if (e.Name.LocalName == "name") yield return (e.Value, security);
                else if (e.Name.LocalName == "hex") yield return (Encoding.UTF8.GetString(Convert.FromHexString(e.Value)), security);
            }
        }
    }

    [DllImport("wlanapi.dll")] private static extern int WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);
    [DllImport("wlanapi.dll")] private static extern int WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern int WlanGetProfileList(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr reserved, out IntPtr profileList);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern int WlanGetProfile(IntPtr clientHandle, ref Guid interfaceGuid, string profileName, IntPtr reserved, out IntPtr profileXml, ref uint flags, IntPtr grantedAccess);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);
}
