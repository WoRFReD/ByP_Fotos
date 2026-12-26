using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using AsistenteFotosAndroid.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace AsistenteFotosAndroid.Services;

public class SmartMediaAnalyzer
{
    private readonly OcrEngine? _ocrEngine;

    private static readonly string[] GreetingKeywords =
    {
        "buenos dias", "buenas tardes", "buenas noches",
        "feliz dia", "feliz lunes", "feliz martes", "feliz miercoles",
        "feliz jueves", "feliz viernes", "feliz sabado", "feliz domingo",
        "feliz semana", "feliz fin de semana", "feliz inicio",
        "dios te bendiga", "bendiciones", "amen", "que tengas un",
        "comparte", "reenvia", "pasalo", "cadena", "chiste", "humor", "jaja", "jajaj"
    };

    private static readonly HashSet<string> AnalyzableImageExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".webp"
    };

    public SmartMediaAnalyzer()
    {
        try
        {
            // Prefer Spanish OCR, fallback to user profile languages
            var esLang = new Language("es-ES");
            if (OcrEngine.IsLanguageSupported(esLang))
            {
                _ocrEngine = OcrEngine.TryCreateFromLanguage(esLang);
            }
            _ocrEngine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch
        {
            _ocrEngine = null;
        }
    }

    public static bool IsGifOrSticker(MediaItemInfo item)
    {
        string ext = Path.GetExtension(item.FileName);
        if (ext.Equals(".gif", StringComparison.OrdinalIgnoreCase))
            return true;

        // WhatsApp/Telegram stickers are typically small .webp files
        if (ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) &&
            (item.Category == MediaCategoryType.WhatsApp || item.Category == MediaCategoryType.Telegram) &&
            (item.SizeBytes == 0 || item.SizeBytes < 260 * 1024))
        {
            return true;
        }

        if (item.RemotePath.Contains("Animated Gifs", StringComparison.OrdinalIgnoreCase) ||
            item.RemotePath.Contains("WhatsApp Stickers", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public static bool CanAnalyzeImage(string filePath)
    {
        return AnalyzableImageExts.Contains(Path.GetExtension(filePath));
    }

    /// <summary>
    /// Fast integrity check used when resuming after an interrupted session to verify
    /// that the last saved photo/file is not truncated or corrupted.
    /// </summary>
    public static bool IsFileIntact(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length <= 0)
                return false;

            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ext is ".jpg" or ".jpeg")
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < 4) return false;
                int b0 = fs.ReadByte();
                int b1 = fs.ReadByte();
                if (b0 != 0xFF || b1 != 0xD8) return false; // Invalid JPEG SOI

                // Check last 16 bytes for JPEG EOI (FF D9)
                long seekPos = Math.Max(0, fs.Length - 16);
                fs.Seek(seekPos, SeekOrigin.Begin);
                byte[] tail = new byte[fs.Length - seekPos];
                int read = fs.Read(tail, 0, tail.Length);
                for (int i = 0; i < read - 1; i++)
                {
                    if (tail[i] == 0xFF && tail[i + 1] == 0xD9)
                        return true;
                }
                return false;
            }

            if (ext == ".png")
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < 16) return false;
                byte[] header = new byte[8];
                if (fs.Read(header, 0, 8) != 8) return false;
                return header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the real camera capture date from EXIF metadata (DateTimeOriginal 0x9003 or DateTime 0x0132).
    /// </summary>
    public static DateTime? TryReadExifDateTaken(string imagePath)
    {
        if (!CanAnalyzeImage(imagePath))
            return null;

        try
        {
            using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);

            // 0x9003 = PropertyTagExifDTOrig (Date Taken), 0x9004 = Digitized, 0x0132 = DateTime
            int[] tags = { 0x9003, 0x9004, 0x0132 };
            foreach (int tag in tags)
            {
                if (!img.PropertyIdList.Contains(tag))
                    continue;

                var prop = img.GetPropertyItem(tag);
                if (prop?.Value == null) continue;

                string raw = Encoding.ASCII.GetString(prop.Value).Trim('\0', ' ');
                // Format is typically "YYYY:MM:DD HH:MM:SS"
                if (raw.Length >= 10)
                {
                    string datePart = raw.Substring(0, 10).Replace(':', '-');
                    string full = raw.Length >= 19 ? $"{datePart}{raw.Substring(10, 9)}" : datePart;
                    if (DateTime.TryParse(full, out DateTime parsed) && parsed.Year >= 1995 && parsed <= DateTime.Now.AddDays(2))
                        return parsed;
                }
            }
        }
        catch
        {
            // No EXIF or unsupported format
        }

        return null;
    }

    public static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        byte[] hash = sha.ComputeHash(stream);
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// Computes a 64-bit perceptual difference hash (dHash) for visual duplicate detection (~2ms).
    /// </summary>
    public static ulong? ComputeDHash(string imagePath)
    {
        if (!CanAnalyzeImage(imagePath))
            return null;

        try
        {
            using var original = new Bitmap(imagePath);
            using var resized = new Bitmap(9, 8);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(original, 0, 0, 9, 8);
            }

            ulong hash = 0;
            int bit = 0;
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    var left = resized.GetPixel(x, y);
                    var right = resized.GetPixel(x + 1, y);
                    int leftLum = (left.R * 299 + left.G * 587 + left.B * 114) / 1000;
                    int rightLum = (right.R * 299 + right.G * 587 + right.B * 114) / 1000;
                    if (leftLum > rightLum)
                    {
                        hash |= (1UL << bit);
                    }
                    bit++;
                }
            }
            return hash;
        }
        catch
        {
            return null;
        }
    }

    public static int HammingDistance(ulong a, ulong b) => BitOperations.PopCount(a ^ b);

    /// <summary>
    /// Detects likely WhatsApp memes, greeting cards ("Buenos días"), and text graphics
    /// using Windows offline OCR + visual flat-color heuristic.
    /// </summary>
    public async Task<bool> IsLikelyWhatsAppMemeAsync(string imagePath)
    {
        if (!CanAnalyzeImage(imagePath))
            return false;

        try
        {
            var (width, height, flatRatio) = AnalyzeVisualProperties(imagePath);

            // Very small graphic/sticker with lots of flat color
            if (width > 0 && width <= 420 && height <= 420 && flatRatio >= 0.48)
                return true;

            string ocrText = await RecognizeTextAsync(imagePath);
            if (string.IsNullOrWhiteSpace(ocrText))
                return false;

            string normalized = RemoveDiacritics(ocrText).ToLowerInvariant();
            var words = normalized
                .Split(new[] { ' ', '\r', '\n', '\t', ',', '.', '!', '?', '¡', '¿', ':', ';', '-', '_', '"' },
                    StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 2)
                .ToList();

            int wordCount = words.Count;
            int charCount = normalized.Replace(" ", "").Length;

            bool hasGreetingKeyword = GreetingKeywords.Any(k => normalized.Contains(k, StringComparison.Ordinal));

            // Rule 1: Classic "Buenos días" / blessing / chain phrase + at least 3 words
            if (hasGreetingKeyword && wordCount >= 3)
                return true;

            // Rule 2: Heavy text overlay (classic meme, joke, quote card, screenshot of text)
            if (wordCount >= 9 && charCount >= 42)
                return true;

            // Rule 3: Graphic/flat-color background + noticeable text
            if (flatRatio >= 0.50 && wordCount >= 4)
                return true;

            return false;
        }
        catch
        {
            return false;
        }
    }

    private static (int Width, int Height, double FlatRatio) AnalyzeVisualProperties(string imagePath)
    {
        try
        {
            using var original = new Bitmap(imagePath);
            int origW = original.Width;
            int origH = original.Height;

            const int sampleSize = 48;
            using var small = new Bitmap(sampleSize, sampleSize);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.DrawImage(original, 0, 0, sampleSize, sampleSize);
            }

            int flatPairs = 0;
            int totalPairs = 0;
            for (int y = 0; y < sampleSize; y++)
            {
                for (int x = 0; x < sampleSize - 1; x++)
                {
                    var c1 = small.GetPixel(x, y);
                    var c2 = small.GetPixel(x + 1, y);
                    int diff = Math.Abs(c1.R - c2.R) + Math.Abs(c1.G - c2.G) + Math.Abs(c1.B - c2.B);
                    if (diff <= 10) flatPairs++;
                    totalPairs++;
                }
            }

            double ratio = totalPairs > 0 ? (double)flatPairs / totalPairs : 0.0;
            return (origW, origH, ratio);
        }
        catch
        {
            return (0, 0, 0.0);
        }
    }

    private async Task<string> RecognizeTextAsync(string imagePath)
    {
        if (_ocrEngine == null)
            return string.Empty;

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(imagePath);
            using var ras = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
            }
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();
            var result = await _ocrEngine.RecognizeAsync(softwareBitmap);
            return result?.Text ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string RemoveDiacritics(string text)
    {
        string normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
