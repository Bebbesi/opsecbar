using System.IO;
using System.Security.Cryptography;
using System.Text;
using OpSecBar.Core;

namespace OpSecBar.Services;

/// <summary>
/// Firma degli aggiornamenti: dice che una release l'ha pubblicata chi ha la chiave privata, e non soltanto qualcuno
/// entrato nell'account GitHub. La chiave privata sta sul PC di chi pubblica e la usa scripts\sign-release.ps1; quella
/// pubblica è Assets\update-key.pub, inclusa nell'app. Finché quel file non c'è le release non sono firmate e resta il
/// solo controllo dell'impronta SHA-256.
/// </summary>
public static class UpdateSignature
{
    /// <summary>Il file della firma sta nella release accanto allo zip, con lo stesso nome più questa estensione.</summary>
    public const string Extension = ".sig";

    /// <summary>Chiave pubblica ECDSA P-256 (X e Y, 64 byte in base64); null se l'app non ne include una.</summary>
    private static readonly string? PublicKey = ReadPublicKey();

    /// <summary>L'app include una chiave: un aggiornamento senza una firma valida non si installa.</summary>
    public static bool Required => PublicKey != null;

    /// <summary>
    /// La firma copre il tag insieme all'impronta dello zip: quella di una versione vecchia, magari con un difetto noto,
    /// non vale se il suo zip viene ripubblicato con un numero più alto. Lo stesso testo lo compone sign-release.ps1.
    /// </summary>
    public static bool IsValid(string tag, string sha256, string signature)
    {
        try
        {
            byte[] key = Convert.FromBase64String(PublicKey!);
            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key[..32], Y = key[32..] }
            });
            byte[] message = Encoding.UTF8.GetBytes($"OpSecBar update\n{tag}\n{sha256.ToLowerInvariant()}\n");
            return ecdsa.VerifyData(message, Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception ex)
        {
            Log.Warn("Controllo della firma: " + ex.Message);
            return false;
        }
    }

    private static string? ReadPublicKey()
    {
        using Stream? stream = typeof(UpdateSignature).Assembly.GetManifestResourceStream("update-key.pub");
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
