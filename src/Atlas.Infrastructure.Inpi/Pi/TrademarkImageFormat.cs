using System.Buffers.Binary;

namespace Atlas.Infrastructure.Inpi.Pi;

/// <summary>
/// Formats d'image de marque acceptés de l'INPI PI (F-007, docs/17 §17) : JPEG, PNG, GIF, WebP, BMP et TIFF — des
/// images matricielles, sans contenu actif. Une réponse n'est servie que si son <c>Content-Type</c> annonce l'un de ces
/// types <b>et</b> si ses premiers octets portent la signature (nombre magique) de l'un d'eux : une page HTML de WAF,
/// un JSON d'erreur ou un SVG (XML pouvant porter du script) ne sont jamais relayés. Le type servi est celui de la
/// signature, jamais l'en-tête INPI.
/// </summary>
internal static class TrademarkImageFormat
{
    /// <summary>En-tête <c>Accept</c> de la requête d'image : les types servis, et eux seuls.</summary>
    public const string AcceptHeader =
        "image/jpeg, image/png, image/gif, image/webp, image/bmp, image/tiff";

    /// <summary>Description journalisée d'une réponse hors contrat.</summary>
    public const string Expected = "une image JPEG, PNG, GIF, WebP, BMP ou TIFF (type annoncé et signature)";

    private static readonly HashSet<string> AcceptedMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg",
        "image/jpg",
        "image/pjpeg",
        "image/png",
        "image/x-png",
        "image/gif",
        "image/webp",
        "image/bmp",
        "image/x-ms-bmp",
        "image/tiff",
    };

    /// <summary>Tailles d'en-tête DIB d'un BMP (BITMAPCOREHEADER à BITMAPV5HEADER) : « BM » consolidé.</summary>
    private static readonly HashSet<uint> BmpInfoHeaderSizes = [12, 16, 40, 52, 56, 64, 108, 124];

    private static ReadOnlySpan<byte> JpegSignature => [0xFF, 0xD8, 0xFF];

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> TiffLittleEndianSignature => [0x49, 0x49, 0x2A, 0x00];

    private static ReadOnlySpan<byte> TiffBigEndianSignature => [0x4D, 0x4D, 0x00, 0x2A];

    /// <summary>Vrai si <paramref name="mediaType"/> (sans paramètres) annonce l'un des formats acceptés.</summary>
    public static bool IsAcceptedMediaType(string? mediaType) =>
        mediaType is not null && AcceptedMediaTypes.Contains(mediaType);

    /// <summary>
    /// Type MIME canonique du format reconnu à sa signature, ou <c>null</c> si <paramref name="content"/> ne commence
    /// par aucune signature acceptée.
    /// </summary>
    public static string? DetectMediaType(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(JpegSignature))
        {
            return "image/jpeg";
        }

        if (content.StartsWith(PngSignature))
        {
            return "image/png";
        }

        if (content.StartsWith("GIF87a"u8) || content.StartsWith("GIF89a"u8))
        {
            return "image/gif";
        }

        if (content.Length >= 12 && content.StartsWith("RIFF"u8) && content[8..12].SequenceEqual("WEBP"u8))
        {
            return "image/webp";
        }

        if (content.Length >= 18 && content.StartsWith("BM"u8)
            && BmpInfoHeaderSizes.Contains(BinaryPrimitives.ReadUInt32LittleEndian(content[14..18])))
        {
            return "image/bmp";
        }

        if (content.StartsWith(TiffLittleEndianSignature) || content.StartsWith(TiffBigEndianSignature))
        {
            return "image/tiff";
        }

        return null;
    }
}
